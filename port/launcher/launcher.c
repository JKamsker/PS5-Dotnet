// Launcher for an installed .NET app (port/deploy.py install-app): a small payload, one copy per app, listed by the
// Payload Manager under the app's name. It does not contain the runtime. It names the app's config in the host's
// launch request (/data/dotnet/launch.req) and asks the Payload Manager on loopback to start the installed host
// (ps5host.elf), which takes the request (see hosts/ps5host/ps5host.cpp, TakeLaunchRequest).
//
// The paths are not compiled in: deploy.py writes "<config path>\n<host ELF path>" after the marker below into each
// app's copy, so one build serves every app.
#include <arpa/inet.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

#define LAUNCH_MARKER "PS5DOTNET-LAUNCH:"
#define LAUNCH_AREA 1024

__attribute__((used)) static volatile char g_launch[LAUNCH_AREA] = LAUNCH_MARKER;

static const char kLaunchRequest[] = "/data/dotnet/launch.req";
static const unsigned short kPayloadManagerPort = 8084;

typedef struct
{
    char reserved[45];
    char message[3075];
} NotifyRequest;

int sceKernelSendNotificationRequest(int device, NotifyRequest* request, size_t size, int blocking);

static void Notify(const char* text)
{
    NotifyRequest request;
    memset(&request, 0, sizeof(request));
    snprintf(request.message, sizeof(request.message), "%s", text);
    sceKernelSendNotificationRequest(0, &request, sizeof(request), 0);
    printf("launcher: %s\n", text);
}

// A payload that returns from main lingers; _exit ends it.
static void Exit(int code)
{
    fflush(stdout);
    _exit(code);
}

static int Fail(const char* what, const char* detail)
{
    char text[600];
    snprintf(text, sizeof(text), ".NET launcher: %s%s%s", what, detail[0] ? ": " : "", detail);
    Notify(text);
    Exit(1);
    return 1;
}

static int WriteRequest(const char* configPath)
{
    int fd = open(kLaunchRequest, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    if (fd < 0)
        return -1;
    size_t length = strlen(configPath);
    int ok = write(fd, configPath, length) == (ssize_t)length && write(fd, "\n", 1) == 1;
    return close(fd) == 0 && ok ? 0 : -1;
}

// POST /loadpayload:<path> to the Payload Manager; returns the HTTP status (0 if there was no answer).
static int StartPayload(const char* elfPath)
{
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0)
        return 0;
    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons(kPayloadManagerPort);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    int status = 0;
    if (connect(fd, (struct sockaddr*)&addr, sizeof(addr)) == 0)
    {
        char request[1400];
        int n = snprintf(request, sizeof(request),
                         "POST /loadpayload:%s HTTP/1.1\r\nHost: 127.0.0.1\r\nX-PLDMGR-Request: 1\r\n"
                         "Content-Length: 0\r\nConnection: close\r\n\r\n",
                         elfPath);
        char response[256] = {0};
        if (n > 0 && n < (int)sizeof(request) && write(fd, request, (size_t)n) == n &&
            read(fd, response, sizeof(response) - 1) > 0)
            sscanf(response, "HTTP/%*s %d", &status);
    }
    close(fd);
    return status;
}

int main(void)
{
    char launch[LAUNCH_AREA];
    for (size_t i = 0; i < LAUNCH_AREA; i++)
        launch[i] = g_launch[i];
    launch[LAUNCH_AREA - 1] = '\0';
    // The marker text must occur in the file only once (deploy.py looks for it), so it is skipped by length here.
    char* config = launch + sizeof(LAUNCH_MARKER) - 1;
    char* host = strchr(config, '\n');
    if (host == NULL || config[0] != '/')
        return Fail("this copy names no app", "install apps with port/deploy.py install-app");
    *host++ = '\0';
    if (access(config, R_OK) != 0)
        return Fail("app config not found", config);
    if (access(host, R_OK) != 0)
        return Fail(".NET host not installed", host);
    if (WriteRequest(config) != 0)
        return Fail("cannot write the launch request", kLaunchRequest);
    int status = StartPayload(host);
    if (status != 200)
    {
        unlink(kLaunchRequest);
        char detail[64];
        snprintf(detail, sizeof(detail), "Payload Manager answered %d", status);
        return Fail("cannot start the .NET host", detail);
    }
    printf("launcher: started %s for %s\n", host, config);
    Exit(0);
    return 0;
}
