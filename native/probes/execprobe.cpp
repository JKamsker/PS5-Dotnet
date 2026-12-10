// execprobe: how much executable memory a payload can commit, and how. CoreCLR's JIT stops getting code heaps after
// a few dozen MiB on the console (CreateCodeHeap: committing the first page of a new heap fails), with W^X on
// (double-mapped shared memory) and off (anonymous RWX), so look for a per-process limit on executable mappings.
// Each test grows in 1 MiB steps up to 1 GiB, touches every page, reports where it stops and why, then frees all.
//   A  anonymous mmap RWX                         (CoreCLR with W^X off, plain allocations)
//   B  1 GiB PROT_NONE reservation, mprotect RWX   (CoreCLR W^X off: reserve, then commit)
//   C  1 GiB PROT_NONE reservation, mprotect RW, write, mprotect RX
//   D  SHM_ANON double mapping: RX view + RW view  (CoreCLR W^X on)
//   E  anonymous mmap RW only (control: plain memory, same steps)
// A runs twice, before and after B-D, to see whether freeing gives the budget back.
// Serves its report on :5095 for 45 s, then _exit(0).
#include <sys/types.h>
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <time.h>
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

static const size_t kStep = 1u << 20;
static const size_t kMaxSteps = 1024;
static const size_t kPage = 16384;
static void* g_chunks[kMaxSteps];

static void touch(void* p, size_t size) {
    for (size_t o = 0; o < size; o += kPage) ((volatile char*)p)[o] = 1;
}

// x86-64 "mov eax, 42; ret", to prove an executable chunk really runs.
static const unsigned char kCode[] = {0xB8, 42, 0, 0, 0, 0xC3};

static bool runs(void* p) {
    typedef int (*Fn)();
    return ((Fn)p)() == 42;
}

static void report(const char* name, size_t steps, int err, const char* where, bool executed) {
    say("%-44s %4zu MiB%s%s%s%s  code ran: %s\n", name, steps, steps == kMaxSteps ? " (cap reached)" : "",
        err ? "  stopped: " : "", err ? where : "", err ? strerror(err) : "", executed ? "yes" : "no");
}

static void test_anon(const char* name, int prot) {
    size_t n = 0;
    int err = 0;
    const char* where = "";
    bool executed = false;
    for (; n < kMaxSteps; n++) {
        void* p = mmap(nullptr, kStep, prot, MAP_PRIVATE | MAP_ANON, -1, 0);
        if (p == MAP_FAILED) { err = errno; where = "mmap "; break; }
        touch(p, kStep);
        if (prot & PROT_EXEC) {
            memcpy(p, kCode, sizeof(kCode));
            if (n == 0 || n % 64 == 0) executed = runs(p);
        }
        g_chunks[n] = p;
    }
    for (size_t i = 0; i < n; i++) munmap(g_chunks[i], kStep);
    report(name, n, err, where, executed);
}

static void test_reserve(const char* name, bool rwThenRx) {
    size_t total = kStep * kMaxSteps;
    char* base = (char*)mmap(nullptr, total, PROT_NONE, MAP_PRIVATE | MAP_ANON, -1, 0);
    if (base == MAP_FAILED) { say("%-44s reserve 1 GiB failed: %s\n", name, strerror(errno)); return; }
    size_t n = 0;
    int err = 0;
    const char* where = "";
    bool executed = false;
    for (; n < kMaxSteps; n++) {
        char* p = base + n * kStep;
        if (rwThenRx) {
            if (mprotect(p, kStep, PROT_READ | PROT_WRITE) != 0) { err = errno; where = "mprotect RW "; break; }
            touch(p, kStep);
            memcpy(p, kCode, sizeof(kCode));
            if (mprotect(p, kStep, PROT_READ | PROT_EXEC) != 0) { err = errno; where = "mprotect RX "; break; }
        } else {
            if (mprotect(p, kStep, PROT_READ | PROT_WRITE | PROT_EXEC) != 0) { err = errno; where = "mprotect RWX "; break; }
            touch(p, kStep);
            memcpy(p, kCode, sizeof(kCode));
        }
        if (n == 0 || n % 64 == 0) executed = runs(p);
    }
    munmap(base, total);
    report(name, n, err, where, executed);
}

static void test_double_mapping() {
    const char* name = "D  SHM_ANON RX view + RW view";
    int fd = shm_open(SHM_ANON, O_RDWR | O_CREAT, S_IRWXU);
    if (fd < 0) { say("%-44s shm_open: %s\n", name, strerror(errno)); return; }
    size_t total = kStep * kMaxSteps;
    if (ftruncate(fd, (off_t)total) != 0) { say("%-44s ftruncate 1 GiB: %s\n", name, strerror(errno)); close(fd); return; }
    char* rx = (char*)mmap(nullptr, total, PROT_NONE, MAP_SHARED, fd, 0);
    if (rx == MAP_FAILED) { say("%-44s reserve view: %s\n", name, strerror(errno)); close(fd); return; }
    size_t n = 0;
    int err = 0;
    const char* where = "";
    bool executed = false;
    for (; n < kMaxSteps; n++) {
        void* rw = mmap(nullptr, kStep, PROT_READ | PROT_WRITE, MAP_SHARED, fd, (off_t)(n * kStep));
        if (rw == MAP_FAILED) { err = errno; where = "mmap RW view "; break; }
        touch(rw, kStep);
        memcpy(rw, kCode, sizeof(kCode));
        g_chunks[n] = rw;
        if (mprotect(rx + n * kStep, kStep, PROT_READ | PROT_EXEC) != 0) { err = errno; where = "mprotect RX view "; break; }
        if (n == 0 || n % 64 == 0) executed = runs(rx + n * kStep);
    }
    for (size_t i = 0; i < n; i++) munmap(g_chunks[i], kStep);
    if (err && n < kMaxSteps && g_chunks[n] && where[0] == 'm' && where[1] == 'p') munmap(g_chunks[n], kStep);
    munmap(rx, total);
    close(fd);
    report(name, n, err, where, executed);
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
    say("execprobe: executable memory limits (1 MiB steps, cap 1 GiB)\n");
    rlimit rl;
    if (getrlimit(RLIMIT_AS, &rl) == 0) say("RLIMIT_AS cur=%llx\n", (unsigned long long)rl.rlim_cur);
    if (getrlimit(RLIMIT_DATA, &rl) == 0) say("RLIMIT_DATA cur=%llx\n", (unsigned long long)rl.rlim_cur);
    test_anon("E  anonymous RW (control)", PROT_READ | PROT_WRITE);
    test_anon("A  anonymous RWX", PROT_READ | PROT_WRITE | PROT_EXEC);
    test_reserve("B  reserve + mprotect RWX", false);
    test_reserve("C  reserve + mprotect RW, write, RX", true);
    test_double_mapping();
    test_anon("A2 anonymous RWX again (after freeing)", PROT_READ | PROT_WRITE | PROT_EXEC);
    say("done\n");
    serve(5095, 45);
    _exit(0);
}
