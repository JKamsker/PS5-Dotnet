// ipcprobe: the OS primitives behind the remaining .NET conformance failures.
// (1) shared mappings (MemoryMappedFile, named Mutex): mmap MAP_SHARED anon/file, shm_open,
// (2) AF_UNIX sockets (UnixDomainSocketEndPoint, NamedPipe*Stream),
// (3) getifaddrs (NetworkInterface), net.inet.tcp.pcblist (IPGlobalProperties), hostname,
// (4) dlopen/dlsym (DllImport("libc"), NativeLibrary.Load).
// v2: msync flags (MemoryMappedView.Flush: EBUSY?), AF_UNIX bind/listen/connect per file system, process-shared
//     pthread mutexes in shared memory (named Mutex).
// Works in /data/dotnet/tmp. Serves its report on :5094 for 45 s, then _exit(0).
#include <sys/types.h>
#include <arpa/inet.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <pthread.h>
#include <net/if.h>
#include <netinet/in.h>
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/mman.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/sysctl.h>
#include <sys/un.h>
#include <sys/utsname.h>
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

#define TRY(label, expr) do { errno = 0; long r_ = (long)(expr); say("%-40s ret=%ld errno=%d (%s)\n", label, r_, errno, strerror(errno)); } while (0)

static const char* kDir = "/data/dotnet/tmp";
static const size_t kSize = 16384 * 4;

static void probe_mmap_case(const char* label, int prot, int flags, int fd) {
    errno = 0;
    void* p = mmap(nullptr, kSize, prot, flags, fd, 0);
    int e = errno;
    say("%-40s %s errno=%d (%s)\n", label, p == MAP_FAILED ? "FAILED" : "ok", e, strerror(e));
    if (p != MAP_FAILED) {
        if (prot & PROT_WRITE) ((volatile char*)p)[0] = 1;
        munmap(p, kSize);
    }
}

static void probe_mmap() {
    say("-- shared mappings\n");
    probe_mmap_case("mmap anon PRIVATE rw", PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE, -1);
    probe_mmap_case("mmap anon SHARED rw", PROT_READ | PROT_WRITE, MAP_ANON | MAP_SHARED, -1);
    probe_mmap_case("mmap anon SHARED r", PROT_READ, MAP_ANON | MAP_SHARED, -1);

    char path[256];
    snprintf(path, sizeof(path), "%s/ipcprobe.map", kDir);
    int fd = open(path, O_RDWR | O_CREAT | O_TRUNC, 0644);
    TRY("open map file", fd);
    TRY("ftruncate map file", ftruncate(fd, kSize));
    probe_mmap_case("mmap file SHARED rw", PROT_READ | PROT_WRITE, MAP_SHARED, fd);
    probe_mmap_case("mmap file SHARED r", PROT_READ, MAP_SHARED, fd);
    probe_mmap_case("mmap file PRIVATE rw", PROT_READ | PROT_WRITE, MAP_PRIVATE, fd);
    probe_mmap_case("mmap file PRIVATE r", PROT_READ, MAP_PRIVATE, fd);
    close(fd);
    unlink(path);

    // A file on the system tmpfs, in case the restriction is per file system.
    int tfd = open("/system_tmp/ipcprobe.map", O_RDWR | O_CREAT | O_TRUNC, 0644);
    TRY("open /system_tmp file", tfd);
    if (tfd >= 0) {
        TRY("ftruncate /system_tmp file", ftruncate(tfd, kSize));
        probe_mmap_case("mmap /system_tmp SHARED rw", PROT_READ | PROT_WRITE, MAP_SHARED, tfd);
        close(tfd);
        unlink("/system_tmp/ipcprobe.map");
    }

    int sfd = shm_open(SHM_ANON, O_RDWR, 0600);
    TRY("shm_open(SHM_ANON)", sfd);
    if (sfd >= 0) {
        TRY("ftruncate shm", ftruncate(sfd, kSize));
        probe_mmap_case("mmap shm SHARED rw", PROT_READ | PROT_WRITE, MAP_SHARED, sfd);
        close(sfd);
    }
    int nfd = shm_open("/ipcprobe", O_RDWR | O_CREAT | O_EXCL, 0600);
    TRY("shm_open(named)", nfd);
    if (nfd >= 0) {
        TRY("ftruncate named shm", ftruncate(nfd, kSize));
        probe_mmap_case("mmap named shm SHARED rw", PROT_READ | PROT_WRITE, MAP_SHARED, nfd);
        close(nfd);
        shm_unlink("/ipcprobe");
    }
}

static void probe_unix_sockets() {
    say("-- AF_UNIX\n");
    TRY("socket(AF_UNIX, STREAM)", socket(AF_UNIX, SOCK_STREAM, 0));
    TRY("socket(AF_UNIX, DGRAM)", socket(AF_UNIX, SOCK_DGRAM, 0));
    int sv[2] = {-1, -1};
    TRY("socketpair(AF_UNIX, STREAM)", socketpair(AF_UNIX, SOCK_STREAM, 0, sv));
    int pfd[2] = {-1, -1};
    TRY("pipe", pipe(pfd));
    TRY("mkfifo", mkfifo("/data/dotnet/tmp/ipcprobe.fifo", 0600));
    unlink("/data/dotnet/tmp/ipcprobe.fifo");
}

static void probe_network() {
    say("-- network info\n");
    struct ifaddrs* ifs = nullptr;
    errno = 0;
    int r = getifaddrs(&ifs);
    say("%-40s ret=%d errno=%d (%s)\n", "getifaddrs", r, errno, strerror(errno));
    for (struct ifaddrs* i = ifs; r == 0 && i != nullptr; i = i->ifa_next) {
        char addr[64] = "-";
        int fam = i->ifa_addr ? i->ifa_addr->sa_family : -1;
        if (fam == AF_INET) inet_ntop(AF_INET, &((sockaddr_in*)i->ifa_addr)->sin_addr, addr, sizeof(addr));
        if (fam == AF_INET6) inet_ntop(AF_INET6, &((sockaddr_in6*)i->ifa_addr)->sin6_addr, addr, sizeof(addr));
        say("  if %-8s fam=%d flags=0x%x %s\n", i->ifa_name, fam, i->ifa_flags, addr);
    }
    if (r == 0) freeifaddrs(ifs);
    TRY("if_nametoindex(lo0)", if_nametoindex("lo0"));

    const char* sysctls[] = {"net.inet.tcp.pcblist", "net.inet.udp.pcblist", "net.inet.tcp.stats", "net.inet.ip.stats",
                             "net.inet.ip.forwarding", "net.inet.ip.ttl", "kern.hostname"};
    for (const char* name : sysctls) {
        size_t len = 0;
        errno = 0;
        int sr = sysctlbyname(name, nullptr, &len, nullptr, 0);
        say("%-40s ret=%d len=%zu errno=%d (%s)\n", name, sr, len, errno, strerror(errno));
    }

    char host[256] = {};
    TRY("gethostname", gethostname(host, sizeof(host)));
    say("  hostname='%s'\n", host);
    struct utsname u = {};
    TRY("uname", uname(&u));
    say("  uname sys='%s' node='%s' rel='%s'\n", u.sysname, u.nodename, u.release);
}

static void probe_dl() {
    say("-- dlopen/dlsym\n");
    const char* libs[] = {nullptr, "libc.so.7", "libc.so", "libc", "libkernel.sprx", "libSceLibcInternal.sprx"};
    for (const char* lib : libs) {
        void* h = dlopen(lib, RTLD_LAZY);
        const char* err = dlerror();
        say("dlopen(%s) = %p %s\n", lib ? lib : "NULL", h, h ? "" : (err ? err : "?"));
        if (h != nullptr) {
            void* f = dlsym(h, "getpid");
            say("  dlsym(getpid) = %p\n", f);
        }
    }
    void* d = dlsym(RTLD_DEFAULT, "getpid");
    const char* derr = dlerror();
    say("dlsym(RTLD_DEFAULT, getpid) = %p %s (real %p)\n", d, d ? "" : (derr ? derr : "?"), (void*)&getpid);
    void* s = dlsym(RTLD_SELF, "strlen");
    say("dlsym(RTLD_SELF, strlen) = %p (real %p)\n", s, (void*)&strlen);
}

static void probe_msync() {
    say("-- msync\n");
    char path[256];
    snprintf(path, sizeof(path), "%s/ipcprobe.sync", kDir);
    int fd = open(path, O_RDWR | O_CREAT | O_TRUNC, 0644);
    ftruncate(fd, kSize);
    void* p = mmap(nullptr, kSize, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (p != MAP_FAILED) {
        ((volatile char*)p)[100] = 42;
        TRY("msync file MS_SYNC", msync(p, kSize, MS_SYNC));
        TRY("msync file MS_ASYNC", msync(p, kSize, MS_ASYNC));
        TRY("msync file MS_INVALIDATE", msync(p, kSize, MS_INVALIDATE));
        TRY("msync file MS_SYNC|MS_INVALIDATE", msync(p, kSize, MS_SYNC | MS_INVALIDATE));
        munmap(p, kSize);
    }
    close(fd);
    unlink(path);
    void* a = mmap(nullptr, kSize, PROT_READ | PROT_WRITE, MAP_ANON | MAP_SHARED, -1, 0);
    if (a != MAP_FAILED) {
        TRY("msync anon MS_SYNC", msync(a, kSize, MS_SYNC));
        TRY("msync anon MS_SYNC|MS_INVALIDATE", msync(a, kSize, MS_SYNC | MS_INVALIDATE));
        munmap(a, kSize);
    }
}

static void probe_unix_bind(const char* path) {
    unlink(path);
    int s = socket(AF_UNIX, SOCK_STREAM, 0);
    sockaddr_un a = {};
    a.sun_family = AF_UNIX;
    strncpy(a.sun_path, path, sizeof(a.sun_path) - 1);
    socklen_t len = (socklen_t)(offsetof(sockaddr_un, sun_path) + strlen(a.sun_path) + 1);
    a.sun_len = (uint8_t)len;
    char label[128];
    snprintf(label, sizeof(label), "bind %s", path);
    TRY(label, bind(s, (sockaddr*)&a, len));
    TRY("  listen", listen(s, 4));
    int c = socket(AF_UNIX, SOCK_STREAM, 0);
    TRY("  connect", connect(c, (sockaddr*)&a, len));
    int acc = accept(s, nullptr, nullptr);
    say("  accept ret=%d errno=%d\n", acc, acc < 0 ? errno : 0);
    if (acc >= 0) {
        TRY("  send", send(c, "ps5", 3, 0));
        char buf[4] = {};
        TRY("  recv", recv(acc, buf, 3, 0));
        close(acc);
    }
    close(c);
    close(s);
    unlink(path);
}

static void probe_unix_paths() {
    say("-- AF_UNIX paths\n");
    probe_unix_bind("/data/dotnet/tmp/ipcprobe.sock");
    probe_unix_bind("/system_tmp/ipcprobe.sock");
    probe_unix_bind("/data/ipcprobe.sock");
    // Unnamed: socketpair data transfer.
    int sv[2] = {-1, -1};
    if (socketpair(AF_UNIX, SOCK_STREAM, 0, sv) == 0) {
        TRY("socketpair send", send(sv[0], "ps5", 3, 0));
        char buf[4] = {};
        TRY("socketpair recv", recv(sv[1], buf, 3, 0));
    }
}

// The PAL's named-mutex path (sharedmemory.cpp): flock on the lock directory and on the shm file, then mmap it.
static void probe_flock() {
    say("-- flock (named mutex)\n");
    int d = open(kDir, O_RDONLY);
    TRY("open dir", d);
    TRY("flock dir LOCK_EX", flock(d, LOCK_EX));
    TRY("flock dir LOCK_UN", flock(d, LOCK_UN));
    TRY("flock dir LOCK_SH|LOCK_NB", flock(d, LOCK_SH | LOCK_NB));
    close(d);
    char path[256];
    snprintf(path, sizeof(path), "%s/ipcprobe.lock", kDir);
    int f = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0666);
    TRY("open lock file", f);
    TRY("flock file LOCK_SH|LOCK_NB", flock(f, LOCK_SH | LOCK_NB));
    TRY("flock file LOCK_EX|LOCK_NB", flock(f, LOCK_EX | LOCK_NB));
    TRY("fchmod 0666", fchmod(f, 0666));
    TRY("ftruncate 16384", ftruncate(f, 16384));
    void* p = mmap(nullptr, 16384, PROT_READ | PROT_WRITE, MAP_SHARED, f, 0);
    say("mmap lock file SHARED %s errno=%d\n", p == MAP_FAILED ? "FAILED" : "ok", p == MAP_FAILED ? errno : 0);
    if (p != MAP_FAILED) munmap(p, 16384);
    close(f);
    unlink(path);
}

// v3: the *at() calls the PAL's shared-memory code uses (mkdirat returned success without a directory?).
static void probe_at_calls() {
    say("-- *at calls\n");
    char path[256];
    snprintf(path, sizeof(path), "%s/atprobe", kDir);
    rmdir(path);
    struct stat st;
    TRY("mkdirat(AT_FDCWD, abs)", mkdirat(AT_FDCWD, path, 0700));
    TRY("  stat after mkdirat", stat(path, &st));
    rmdir(path);
    int d = open(kDir, O_RDONLY | O_DIRECTORY);
    TRY("mkdirat(dirfd, rel)", mkdirat(d, "atprobe", 0700));
    TRY("  stat after mkdirat", stat(path, &st));
    TRY("openat(dirfd, rel, O_DIRECTORY)", openat(d, "atprobe", O_RDONLY | O_NOFOLLOW | O_DIRECTORY));
    TRY("openat(AT_FDCWD, abs, O_DIRECTORY)", openat(AT_FDCWD, path, O_RDONLY | O_NOFOLLOW | O_DIRECTORY));
    TRY("unlinkat(dirfd, rel, AT_REMOVEDIR)", unlinkat(d, "atprobe", AT_REMOVEDIR));
    TRY("  stat after unlinkat", stat(path, &st));
    rmdir(path);
    TRY("mkdir(abs)", mkdir(path, 0700));
    TRY("  stat after mkdir", stat(path, &st));
    int f = openat(d, "atprobe.file", O_RDWR | O_CREAT, 0600);
    TRY("openat(dirfd, rel, O_CREAT)", f);
    TRY("fchmodat", fchmodat(d, "atprobe.file", 0600, 0));
    TRY("unlinkat(dirfd, file)", unlinkat(d, "atprobe.file", 0));
    close(f);
    rmdir(path);
    close(d);
}

static void probe_pshared() {
    say("-- process-shared mutex\n");
    void* p = mmap(nullptr, kSize, PROT_READ | PROT_WRITE, MAP_ANON | MAP_SHARED, -1, 0);
    if (p == MAP_FAILED) return;
    pthread_mutexattr_t attr;
    TRY("mutexattr_init", pthread_mutexattr_init(&attr));
    TRY("mutexattr_setpshared(SHARED)", pthread_mutexattr_setpshared(&attr, PTHREAD_PROCESS_SHARED));
    TRY("mutexattr_settype(RECURSIVE)", pthread_mutexattr_settype(&attr, PTHREAD_MUTEX_RECURSIVE));
    pthread_mutex_t* m = (pthread_mutex_t*)p;
    TRY("mutex_init (shared, recursive)", pthread_mutex_init(m, &attr));
    TRY("mutex_lock", pthread_mutex_lock(m));
    TRY("mutex_unlock", pthread_mutex_unlock(m));
    pthread_mutexattr_t plain;
    pthread_mutexattr_init(&plain);
    pthread_mutexattr_setpshared(&plain, PTHREAD_PROCESS_SHARED);
    TRY("mutex_init (shared only)", pthread_mutex_init(m + 1, &plain));
    TRY("mutex_lock (shared only)", pthread_mutex_lock(m + 1));
    TRY("mutex_unlock (shared only)", pthread_mutex_unlock(m + 1));
    munmap(p, kSize);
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
    say("ipcprobe\n");
    mkdir(kDir, 0755);
    probe_mmap();
    probe_unix_sockets();
    probe_network();
    probe_dl();
    probe_msync();
    probe_unix_paths();
    probe_pshared();
    probe_flock();
    probe_at_calls();
    serve(5094, 45);
    _exit(0);
}
