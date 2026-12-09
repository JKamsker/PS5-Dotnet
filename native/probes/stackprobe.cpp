// stackprobe: what pthread_attr_get_np + pthread_attr_getstack report on the PS5 compared with where a thread's
// stack really is (address of a local), for the main thread and for threads created with several stack sizes.
// CoreCLR derives its stack limit from these values (PAL CPalThread::GetStackLimit).
// Serves its report on :5093 for 45 s, then _exit(0).
#include <sys/types.h>
#include <errno.h>
#include <stddef.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <pthread.h>
#include <pthread_np.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

static char g_report[16384];
static size_t g_len;

static void say(const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(g_report + g_len, sizeof(g_report) - g_len, fmt, ap);
    va_end(ap);
    if (n > 0) g_len += (size_t)n < sizeof(g_report) - g_len ? (size_t)n : sizeof(g_report) - g_len - 1;
}

static void report(const char* label) {
    volatile char local = 0;
    uintptr_t sp = (uintptr_t)&local;
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    int st = pthread_attr_get_np(pthread_self(), &attr);
    void* addr = nullptr;
    size_t size = 0, guard = 0;
    int st2 = pthread_attr_getstack(&attr, &addr, &size);
    pthread_attr_getguardsize(&attr, &guard);
    pthread_attr_destroy(&attr);
    uintptr_t lo = (uintptr_t)addr, hi = lo + size;
    say("%-14s get_np=%d getstack=%d addr=%#lx size=%#zx (%zu KiB) guard=%#zx top=%#lx local=%#lx "
        "local-addr=%ld KiB top-local=%ld KiB inside=%s\n",
        label, st, st2, (unsigned long)lo, size, size >> 10, guard, (unsigned long)hi, (unsigned long)sp,
        (long)(sp - lo) / 1024, (long)(hi - sp) / 1024, (sp >= lo && sp < hi) ? "yes" : "NO");
}

static void* thread_main(void* arg) {
    report((const char*)arg);
    return nullptr;
}

static void run_thread(const char* label, size_t stack_size) {
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    if (stack_size != 0) {
        int st = pthread_attr_setstacksize(&attr, stack_size);
        if (st != 0) say("%-14s setstacksize(%zu) failed: %d\n", label, stack_size, st);
    } else {
        size_t def = 0;
        pthread_attr_getstacksize(&attr, &def);
        say("%-14s default attr stacksize=%zu KiB\n", label, def >> 10);
    }
    pthread_t t;
    int st = pthread_create(&t, &attr, thread_main, (void*)label);
    pthread_attr_destroy(&attr);
    if (st != 0) {
        say("%-14s pthread_create failed: %d\n", label, st);
        return;
    }
    pthread_join(t, nullptr);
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
    say("stackprobe\n");
    report("main");
    run_thread("thread-default", 0);
    run_thread("thread-256K", 256 * 1024);
    run_thread("thread-1.5M", 1536 * 1024);
    run_thread("thread-8M", 8 * 1024 * 1024);
    serve(5093, 45);
    _exit(0);
}
