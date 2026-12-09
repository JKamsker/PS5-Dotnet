// Follow-up probe to capprobe v2:
//  1. Find the real layout of the signal ucontext the PS5 delivers (SDK header gave rip=6, rsp=0),
//     then check that edits at the discovered offsets take effect (needed for CoreCLR's
//     hardware-exception -> managed-exception path and thread hijacking).
//  2. Find how much memory can be committed when mapping MAP_FIXED inside a
//     sceKernelReserveVirtualRange region (plain mmap stops at ~1.2 GiB total).
// Report served over HTTP on :5090.
#include <arpa/inet.h>
#include <errno.h>
#include <netinet/in.h>
#include <setjmp.h>
#include <signal.h>
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/ucontext.h>
#include <time.h>
#include <unistd.h>

#include <string>

#include <ps5/klog.h>

extern "C" int sceKernelReserveVirtualRange(void** addr, size_t len, int flags, size_t alignment);

static std::string g_report;
static void out(const char* fmt, ...) {
  char line[1024];
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(line, sizeof line, fmt, ap);
  va_end(ap);
  g_report += line;
  g_report += "\n";
  klog_printf("[ctxprobe] %s\n", line);
}

static const uint64_t MAGIC_A = 0x1122334455667788ULL;
static const uint64_t MAGIC_D = 0x99aabbccddeeff00ULL;
static const uint64_t MAGIC_B = 0x0badc0de0badc0deULL;

static sigjmp_buf g_jb;
static volatile int g_mode = 0;  // 0 = dump, 1 = edit
static volatile int g_hits = 0;
static uint8_t g_dump[2048];
static volatile int g_rip_off = -1, g_rax_off = -1;
static volatile uintptr_t g_ctx_ptr = 0, g_info_ptr = 0, g_handler_sp = 0;

extern "C" char ctx_fault_insn[];

static void handler(int, siginfo_t* si, void* ctx) {
  uint8_t marker;
  g_handler_sp = (uintptr_t)&marker;
  g_ctx_ptr = (uintptr_t)ctx;
  g_info_ptr = (uintptr_t)si;
  if (++g_hits > 3) siglongjmp(g_jb, 3);
  if (g_mode == 0) {
    memcpy(g_dump, ctx, sizeof g_dump);
    siglongjmp(g_jb, 1);
  }
  uint8_t* c = (uint8_t*)ctx;
  uint64_t rip;
  memcpy(&rip, c + g_rip_off, 8);
  rip += 2;  // skip "movl (%rcx),%eax" = 8b 01
  memcpy(c + g_rip_off, &rip, 8);
  uint64_t v = 0x5150;
  memcpy(c + g_rax_off, &v, 8);
}

// rax=MAGIC_A, rdx=MAGIC_D, rbx=MAGIC_B, rcx=0 -> fault reading (%rcx). Returns rax afterwards.
__attribute__((noinline)) static uint64_t do_fault() {
  uint64_t rax = MAGIC_A, rdx = MAGIC_D, rbx = MAGIC_B, rcx = 0;
  __asm__ volatile(
      ".globl ctx_fault_insn\n"
      "ctx_fault_insn:\n"
      "  movl (%%rcx), %%eax\n"
      : "+a"(rax), "+d"(rdx), "+b"(rbx), "+c"(rcx)
      :
      : "memory");
  return rax;
}

static void find_offsets() {
  out("-- ucontext layout --");
  out("SDK: sizeof(ucontext_t)=%zu off(uc_mcontext)=%zu off(mc_rip)=%zu off(mc_rsp)=%zu off(mc_rax)=%zu",
      sizeof(ucontext_t), offsetof(ucontext_t, uc_mcontext), offsetof(ucontext_t, uc_mcontext.mc_rip),
      offsetof(ucontext_t, uc_mcontext.mc_rsp), offsetof(ucontext_t, uc_mcontext.mc_rax));
  uint8_t local;
  uintptr_t mystack = (uintptr_t)&local;
  g_mode = 0;
  g_hits = 0;
  if (sigsetjmp(g_jb, 1) == 0) do_fault();
  out("handler: ctx=%p siginfo=%p handler_sp=%p caller_sp~%p", (void*)g_ctx_ptr, (void*)g_info_ptr,
      (void*)g_handler_sp, (void*)mystack);
  uintptr_t insn = (uintptr_t)ctx_fault_insn;
  for (int off = 0; off + 8 <= (int)sizeof g_dump; off += 8) {
    uint64_t v;
    memcpy(&v, g_dump + off, 8);
    const char* what = nullptr;
    if (v == insn) { what = "RIP (fault insn)"; if (g_rip_off < 0) g_rip_off = off; }
    else if (v == MAGIC_A) { what = "RAX"; if (g_rax_off < 0) g_rax_off = off; }
    else if (v == MAGIC_D) what = "RDX";
    else if (v == MAGIC_B) what = "RBX";
    else if (v > mystack - 0x10000 && v < mystack + 0x10000) what = "stack-ish (RSP/RBP?)";
    if (what) out("  ctx+0x%03x = 0x%016llx  %s", off, (unsigned long long)v, what);
  }
  // also print the first 0x60 bytes raw to identify the header
  for (int off = 0; off < 0x60; off += 16) {
    uint64_t a, b;
    memcpy(&a, g_dump + off, 8);
    memcpy(&b, g_dump + off + 8, 8);
    out("  raw+0x%02x: %016llx %016llx", off, (unsigned long long)a, (unsigned long long)b);
  }
}

static void test_edit() {
  if (g_rip_off < 0 || g_rax_off < 0) { out("ctx.edit SKIP (offsets not found rip=%d rax=%d)", g_rip_off, g_rax_off); return; }
  g_mode = 1;
  g_hits = 0;
  uint64_t rax = 0;
  int jr = sigsetjmp(g_jb, 1);
  if (jr == 0) rax = do_fault();
  g_mode = 0;
  out("ctx.edit(rip_off=0x%x rax_off=0x%x)  %s  jr=%d rax=0x%llx hits=%d", g_rip_off, g_rax_off,
      (jr == 0 && rax == 0x5150) ? "PASS" : "FAIL", jr, (unsigned long long)rax, g_hits);
}

static void test_commit_in_reserved() {
  out("-- commit inside sceKernelReserveVirtualRange --");
  const size_t RES = 16ULL << 30, CH = 256ULL << 20;
  void* base = nullptr;
  int r = sceKernelReserveVirtualRange(&base, RES, 0, 0x200000);
  out("reserve 16G: ret=0x%x base=%p", r, base);
  if (r != 0) return;
  // what does the reservation look like to mmap? try plain mmap afterwards too
  size_t mapped = 0;
  int e = 0;
  for (size_t off = 0; off + CH <= RES; off += CH) {
    void* p = mmap((char*)base + off, CH, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE | MAP_FIXED, -1, 0);
    if (p == MAP_FAILED) { e = errno; break; }
    mapped += CH;
  }
  out("MAP_FIXED RW 256MiB chunks inside: %zu MiB mapped (stop errno=%d)", mapped >> 20, e);
  // touch up to 2 GiB of it, 1 byte per 16 KiB page
  size_t touch = mapped < (2ULL << 30) ? mapped : (2ULL << 30);
  for (size_t o = 0; o < touch; o += 16384) ((volatile char*)base)[o] = 1;
  out("touched %zu MiB OK", touch >> 20);
  // PROT_NONE commit-less reserve inside (GC style: reserve then mprotect)
  munmap(base, RES);
  base = nullptr;
  r = sceKernelReserveVirtualRange(&base, RES, 0, 0x200000);
  void* p = r ? MAP_FAILED : mmap(base, RES, PROT_NONE, MAP_ANON | MAP_PRIVATE | MAP_FIXED, -1, 0);
  out("MAP_FIXED PROT_NONE 16G over reservation: %s errno=%d", p == MAP_FAILED ? "FAIL" : "PASS", p == MAP_FAILED ? errno : 0);
  if (p != MAP_FAILED) {
    int m = mprotect((char*)base + (8ULL << 30), 512ULL << 20, PROT_READ | PROT_WRITE);
    if (m == 0) for (size_t o = 0; o < (512ULL << 20); o += 16384) ((volatile char*)base + (8ULL << 30))[o] = 1;
    out("  mprotect 512MiB RW in the middle + touch: %s errno=%d", m == 0 ? "PASS" : "FAIL", m ? errno : 0);
  }
  if (base) munmap(base, RES);
  void* hint = mmap((void*)0x1000000000ULL, 4ULL << 30, PROT_NONE, MAP_ANON | MAP_PRIVATE, -1, 0);
  out("plain mmap 4G PROT_NONE with hint 0x1000000000: %s addr=%p errno=%d", hint == MAP_FAILED ? "FAIL" : "PASS",
      hint, hint == MAP_FAILED ? errno : 0);
  if (hint != MAP_FAILED) munmap(hint, 4ULL << 30);
}

static void serve(int port, int seconds) {
  int ls = socket(AF_INET, SOCK_STREAM, 0);
  int one = 1;
  setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
  sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(port);
  if (bind(ls, (sockaddr*)&a, sizeof a) || listen(ls, 8)) return;
  time_t end = time(nullptr) + seconds;
  while (time(nullptr) < end) {
    fd_set fs;
    FD_ZERO(&fs);
    FD_SET(ls, &fs);
    timeval tv = {1, 0};
    if (select(ls + 1, &fs, nullptr, nullptr, &tv) <= 0) continue;
    int c = accept(ls, nullptr, nullptr);
    if (c < 0) continue;
    usleep(20000);
    char hdr[128];
    int hl = snprintf(hdr, sizeof hdr, "HTTP/1.1 200 OK\r\nContent-Length: %zu\r\nConnection: close\r\n\r\n", g_report.size());
    send(c, hdr, hl, 0);
    send(c, g_report.data(), g_report.size(), 0);
    close(c);
  }
  close(ls);
}

int main() {
  static char alt[65536];
  stack_t ss = {};
  ss.ss_sp = alt;
  ss.ss_size = sizeof alt;
  sigaltstack(&ss, nullptr);
  struct sigaction sa = {};
  sa.sa_sigaction = handler;
  sa.sa_flags = SA_SIGINFO | SA_NODEFER;
  sigemptyset(&sa.sa_mask);
  sigaction(SIGSEGV, &sa, nullptr);
  sigaction(SIGBUS, &sa, nullptr);
  out("ctxprobe v1");
  find_offsets();
  test_edit();
  test_commit_in_reserved();
  out("END");
  serve(5090, 180);
  return 0;
}
