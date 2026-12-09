// ctxprobe2: (1) where the FPU/XMM state and mc_len/mc_fpformat live in the PS5 signal ucontext,
// (2) which cpuset size the kernel accepts for cpuset_getaffinity, and the real affinity mask.
// Serves its report on :5093 for 45 s, then _exit(0).
#include <sys/types.h>
#include <errno.h>
#include <stddef.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <setjmp.h>
#include <signal.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/cpuset.h>
#include <sys/param.h>
#include <sys/socket.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

static char g_report[32768];
static size_t g_len;

static void say(const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(g_report + g_len, sizeof(g_report) - g_len, fmt, ap);
    va_end(ap);
    if (n > 0) g_len += (size_t)n < sizeof(g_report) - g_len ? (size_t)n : sizeof(g_report) - g_len - 1;
}

static const uint64_t kXmmMagic = 0x1122334455667788ull;
static const uint32_t kMxcsrMagic = 0x1FA0;  // default 0x1F80 with FZ bit (0x8000) off, DAZ (0x40) set... distinct
static uint8_t g_ctx[0x1000];
static sigjmp_buf g_jmp;

extern "C" void ctx2_fault_insn();

static void on_segv(int, siginfo_t*, void* uc) {
    memcpy(g_ctx, uc, sizeof(g_ctx));
    siglongjmp(g_jmp, 1);
}

static void probe_context() {
    stack_t ss = {};
    static uint8_t altstack[65536];
    ss.ss_sp = altstack;
    ss.ss_size = sizeof(altstack);
    sigaltstack(&ss, nullptr);
    struct sigaction sa = {};
    sa.sa_sigaction = on_segv;
    sa.sa_flags = SA_SIGINFO | SA_ONSTACK;
    sigaction(SIGSEGV, &sa, nullptr);
    sigaction(SIGBUS, &sa, nullptr);

    if (sigsetjmp(g_jmp, 1) == 0) {
        uint64_t pat[2] = {kXmmMagic, ~kXmmMagic};
        uint32_t mx = kMxcsrMagic;
        __asm__ volatile(
            "ldmxcsr %1\n\t"
            "movdqu %0, %%xmm0\n\t"
            "movdqu %0, %%xmm7\n\t"
            "xor %%ecx, %%ecx\n\t"
            ".globl ctx2_fault_insn\n"
            "ctx2_fault_insn:\n\t"
            "movl (%%rcx), %%eax\n\t"
            :
            : "m"(pat), "m"(mx)
            : "rax", "rcx", "xmm0", "xmm7", "memory");
    }
    uint32_t restore = 0x1F80;
    __asm__ volatile("ldmxcsr %0" : : "m"(restore));

    say("sizeof(ucontext_t) SDK = 0x%zx, offsetof uc_mcontext = 0x%zx, sizeof(mcontext_t) = 0x%zx\n",
        sizeof(ucontext_t), offsetof(ucontext_t, uc_mcontext), sizeof(mcontext_t));
    say("SDK offsets: mc_rip 0x%zx mc_len 0x%zx mc_fpformat 0x%zx mc_ownedfp 0x%zx mc_flags 0x%zx mc_fpstate 0x%zx "
        "mc_fsbase 0x%zx mc_xfpustate 0x%zx mc_xfpustate_len 0x%zx\n",
        offsetof(ucontext_t, uc_mcontext.mc_rip), offsetof(ucontext_t, uc_mcontext.mc_len),
        offsetof(ucontext_t, uc_mcontext.mc_fpformat), offsetof(ucontext_t, uc_mcontext.mc_ownedfp),
        offsetof(ucontext_t, uc_mcontext.mc_flags), offsetof(ucontext_t, uc_mcontext.mc_fpstate),
        offsetof(ucontext_t, uc_mcontext.mc_fsbase), offsetof(ucontext_t, uc_mcontext.mc_xfpustate),
        offsetof(ucontext_t, uc_mcontext.mc_xfpustate_len));
    say("fault rip expected %p\n", (void*)&ctx2_fault_insn);
    for (size_t off = 0; off + 8 <= sizeof(g_ctx); off += 4) {
        uint64_t v;
        memcpy(&v, g_ctx + off, 8);
        uint32_t v32 = (uint32_t)v;
        if (v == kXmmMagic) say("  xmm magic at 0x%zx\n", off);
        if (v == (uint64_t)(uintptr_t)&ctx2_fault_insn && off % 8 == 0) say("  rip at 0x%zx\n", off);
        if (v32 == kMxcsrMagic) say("  mxcsr magic (32-bit) at 0x%zx\n", off);
        if (v32 == sizeof(mcontext_t) && off % 8 == 0) say("  value sizeof(mcontext_t) at 0x%zx\n", off);
        if (v32 == 0x10002 && off % 8 == 0) say("  0x10002 (_MC_FPFMT_XMM) at 0x%zx\n", off);
        if ((v32 == 0x20001 || v32 == 0x20002) && off % 8 == 0) say("  0x%x (_MC_FPOWNED_*) at 0x%zx\n", v32, off);
    }
    say("first 0x400 bytes of ucontext:\n");
    for (size_t off = 0; off < 0x400; off += 32) {
        say("  %03zx:", off);
        for (size_t i = 0; i < 32; i += 8) {
            uint64_t v;
            memcpy(&v, g_ctx + off + i, 8);
            say(" %016llx", (unsigned long long)v);
        }
        say("\n");
    }
}

static void probe_cpuset() {
    say("sizeof(cpuset_t) SDK = %zu, CPU_SETSIZE = %d\n", sizeof(cpuset_t), (int)CPU_SETSIZE);
    for (size_t sz = 8; sz <= 512; sz *= 2) {
        uint8_t buf[512] = {};
        int r = cpuset_getaffinity(CPU_LEVEL_WHICH, CPU_WHICH_TID, -1, sz, (cpuset_t*)buf);
        say("cpuset_getaffinity(tid, size %zu) = %d errno %d mask", sz, r, r ? errno : 0);
        if (r == 0) for (size_t i = 0; i < sz && i < 32; i++) say(" %02x", buf[i]);
        say("\n");
        if (r == 0) {
            int r2 = cpuset_getaffinity(CPU_LEVEL_WHICH, CPU_WHICH_PID, -1, sz, (cpuset_t*)buf);
            say("  pid level same size = %d errno %d\n", r2, r2 ? errno : 0);
            int r3 = cpuset_getaffinity(CPU_LEVEL_ROOT, CPU_WHICH_PID, -1, sz, (cpuset_t*)buf);
            say("  root set = %d errno %d mask", r3, r3 ? errno : 0);
            if (r3 == 0) for (size_t i = 0; i < sz && i < 32; i++) say(" %02x", buf[i]);
            say("\n");
            break;
        }
    }
    say("sysconf(_SC_NPROCESSORS_ONLN) = %ld, _SC_NPROCESSORS_CONF = %ld\n", sysconf(_SC_NPROCESSORS_ONLN),
        sysconf(_SC_NPROCESSORS_CONF));
}

static void serve(int port, int seconds) {
    int s = socket(AF_INET, SOCK_STREAM, 0);
    int one = 1;
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
    sockaddr_in a = {};
    a.sin_family = AF_INET;
    a.sin_port = htons(port);
    if (bind(s, (sockaddr*)&a, sizeof(a)) != 0 || listen(s, 4) != 0) return;
    time_t end = time(nullptr) + seconds;
    while (time(nullptr) < end) {
        fd_set fds;
        FD_ZERO(&fds);
        FD_SET(s, &fds);
        timeval tv = {1, 0};
        if (select(s + 1, &fds, nullptr, nullptr, &tv) <= 0) continue;
        int c = accept(s, nullptr, nullptr);
        if (c < 0) continue;
        char req[1024];
        (void)read(c, req, sizeof(req));
        char hdr[128];
        int n = snprintf(hdr, sizeof(hdr), "HTTP/1.0 200 OK\r\nContent-Type: text/plain\r\nContent-Length: %zu\r\n\r\n", g_len);
        (void)write(c, hdr, n);
        (void)write(c, g_report, g_len);
        close(c);
    }
    close(s);
}

int main() {
    say("ctxprobe2\n");
    probe_cpuset();
    probe_context();
    FILE* f = fopen("/data/ps5dotnet/ctxprobe2.txt", "w");
    if (f) {
        fwrite(g_report, 1, g_len, f);
        fclose(f);
    }
    serve(5093, 45);
    _exit(0);
}
