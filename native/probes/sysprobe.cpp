// sysprobe: answers port questions in one run.
// (1) which file metadata calls work on /data (System.Native CopyFile: futimens/futimes/fchmod/sendfile),
// (2) which process-information sources exist (kern.proc sysctls, getrusage, CPU clocks) for Environment.WorkingSet
//     and System.Diagnostics.Process, (3) whether /tmp exists.
// Serves its report on :5093 for 45 s, then _exit(0).
#include <sys/types.h>
#include <errno.h>
#include <stddef.h>
#include <arpa/inet.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/sysctl.h>
#include <sys/time.h>
#include <sys/uio.h>
#include <sys/user.h>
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

#define TRY(label, expr) do { errno = 0; long r_ = (long)(expr); say("%-34s ret=%ld errno=%d (%s)\n", label, r_, errno, strerror(errno)); } while (0)

static void probe_files() {
    say("== files\n");
    const char* a = "/data/dotnet/sysprobe-a.bin";
    const char* b = "/data/dotnet/sysprobe-b.bin";
    int fa = open(a, O_CREAT | O_TRUNC | O_RDWR, 0644);
    char buf[4096] = {1};
    (void)write(fa, buf, sizeof(buf));
    int fb = open(b, O_CREAT | O_TRUNC | O_RDWR, 0644);
    say("open a=%d b=%d\n", fa, fb);
    struct stat st;
    TRY("fstat", fstat(fa, &st));
    struct timespec ts[2] = {st.st_atim, st.st_mtim};
    TRY("futimens", futimens(fb, ts));
    struct timeval tv[2] = {{st.st_atim.tv_sec, 0}, {st.st_mtim.tv_sec, 0}};
    TRY("futimes", futimes(fb, tv));
    TRY("utimensat", utimensat(AT_FDCWD, b, ts, 0));
    TRY("fchmod", fchmod(fb, 0644));
    TRY("chmod", chmod(b, 0644));
    off_t sent = 0;
    TRY("sendfile(file->file)", sendfile(fa, fb, 0, 4096, nullptr, &sent, 0));
    TRY("posix_fallocate", posix_fallocate(fb, 0, 8192));
    TRY("fsync", fsync(fb));
    TRY("flock(LOCK_EX|LOCK_NB)", flock(fb, 2 | 4));
    TRY("lseek", lseek(fa, 0, SEEK_SET));
    close(fa);
    close(fb);
    unlink(a);
    unlink(b);
    TRY("access(/tmp)", access("/tmp", 0));
    TRY("access(/var/tmp)", access("/var/tmp", 0));
    TRY("access(/usr/share/zoneinfo)", access("/usr/share/zoneinfo", 0));
    TRY("access(/etc/localtime)", access("/etc/localtime", 0));
    TRY("access(/etc/ssl)", access("/etc/ssl", 0));
    TRY("access(/etc/hosts)", access("/etc/hosts", 0));
    TRY("access(/etc/resolv.conf)", access("/etc/resolv.conf", 0));
    TRY("access(/dev/shm)", access("/dev/shm", 0));
}

static void probe_proc() {
    say("== process info (pid %d)\n", (int)getpid());
    int pid = getpid();
    struct { const char* name; int mib[4]; u_int len; } cases[] = {
        {"KERN_PROC_PID", {CTL_KERN, KERN_PROC, KERN_PROC_PID, pid}, 4},
        {"KERN_PROC_PID|INC_THREAD", {CTL_KERN, KERN_PROC, KERN_PROC_PID | KERN_PROC_INC_THREAD, pid}, 4},
        {"KERN_PROC_PROC", {CTL_KERN, KERN_PROC, KERN_PROC_PROC, 0}, 3},
        {"KERN_PROC_ALL", {CTL_KERN, KERN_PROC, KERN_PROC_ALL, 0}, 3},
        {"KERN_PROC_PATHNAME", {CTL_KERN, KERN_PROC, KERN_PROC_PATHNAME, pid}, 4},
        {"KERN_PROC_ARGS", {CTL_KERN, KERN_PROC, KERN_PROC_ARGS, pid}, 4},
        {"KERN_PROC_VMMAP", {CTL_KERN, KERN_PROC, KERN_PROC_VMMAP, pid}, 4},
        {"KERN_PROC_RLIMIT", {CTL_KERN, KERN_PROC, KERN_PROC_RLIMIT, pid}, 4},
    };
    static char out[1 << 20];
    for (auto& c : cases) {
        size_t size = 0;
        errno = 0;
        int r1 = sysctl(c.mib, c.len, nullptr, &size, nullptr, 0);
        int e1 = errno;
        size_t size2 = sizeof(out);
        errno = 0;
        int r2 = sysctl(c.mib, c.len, out, &size2, nullptr, 0);
        say("%-26s probe ret=%d errno=%d size=%zu | read ret=%d errno=%d size=%zu\n", c.name, r1, e1, size, r2, errno, size2);
        if (r2 == 0 && size2 >= sizeof(struct kinfo_proc) && (c.mib[2] & ~KERN_PROC_INC_THREAD) == KERN_PROC_PID) {
            auto* kp = (struct kinfo_proc*)out;
            say("   ki_structsize=%d (ours %zu) pid=%d comm=%.19s rssize=%ld pages vsize=%zu nthreads=%d start=%ld\n",
                kp->ki_structsize, sizeof(struct kinfo_proc), kp->ki_pid, kp->ki_comm, (long)kp->ki_rssize,
                (size_t)kp->ki_size, kp->ki_numthreads, (long)kp->ki_start.tv_sec);
        }
    }
    int mibname[4];
    size_t mlen = 4;
    TRY("sysctlnametomib(kern.proc.pid)", sysctlnametomib("kern.proc.pid", mibname, &mlen));
    say("   -> mib len %zu: %d %d %d\n", mlen, mibname[0], mibname[1], mibname[2]);
    struct rusage ru;
    errno = 0;
    int r = getrusage(RUSAGE_SELF, &ru);
    say("getrusage ret=%d errno=%d utime=%ld.%06ld stime=%ld.%06ld maxrss=%ld KiB\n", r, errno, (long)ru.ru_utime.tv_sec,
        (long)ru.ru_utime.tv_usec, (long)ru.ru_stime.tv_sec, (long)ru.ru_stime.tv_usec, ru.ru_maxrss);
    struct timespec t;
    TRY("clock_gettime(PROCESS_CPUTIME)", clock_gettime(CLOCK_PROCESS_CPUTIME_ID, &t));
    TRY("clock_gettime(THREAD_CPUTIME)", clock_gettime(CLOCK_THREAD_CPUTIME_ID, &t));
    TRY("clock_gettime(UPTIME)", clock_gettime(CLOCK_UPTIME, &t));
    size_t pagesize_len = sizeof(int);
    int pagesize = 0;
    TRY("sysctlbyname(hw.pagesize)", sysctlbyname("hw.pagesize", &pagesize, &pagesize_len, nullptr, 0));
    say("   hw.pagesize=%d getpagesize=%d\n", pagesize, getpagesize());
    struct timeval boottime;
    size_t bl = sizeof(boottime);
    TRY("sysctlbyname(kern.boottime)", sysctlbyname("kern.boottime", &boottime, &bl, nullptr, 0));
    char host[256] = {};
    TRY("gethostname", gethostname(host, sizeof(host)));
    say("   hostname='%s'\n", host);
    char* tz = getenv("TZ");
    say("TZ env=%s\n", tz ? tz : "(unset)");
    time_t now = time(nullptr);
    struct tm lt;
    localtime_r(&now, &lt);
    say("localtime: gmtoff=%ld zone=%s isdst=%d\n", (long)lt.tm_gmtoff, lt.tm_zone ? lt.tm_zone : "(null)", lt.tm_isdst);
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
    say("sysprobe\n");
    probe_files();
    probe_proc();
    serve(5093, 45);
    _exit(0);
}
