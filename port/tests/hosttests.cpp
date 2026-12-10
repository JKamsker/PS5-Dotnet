// Unit tests for the ps5host pieces that don't need the console: componentdeps.cpp (AssemblyDependencyResolver's
// hostpolicy calls) and runtimeconfig.cpp. Built and run natively by run-host-tests.sh.
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

#include <string>

#include "componentdeps.h"
#include "runtimeconfig.h"

typedef void (*ResultFn)(const char*, const char*, const char*);
typedef void (*ErrFn)(const char*);
typedef int (*ResolveFn)(const char*, ResultFn);
typedef ErrFn (*SetErrFn)(ErrFn);

static int s_failures;
static std::string s_assemblies, s_native, s_resources, s_error;

#define EXPECT(cond)                                                              \
    do                                                                            \
    {                                                                             \
        if (!(cond))                                                              \
        {                                                                         \
            printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);                \
            s_failures++;                                                         \
        }                                                                         \
    } while (0)

static void OnResult(const char* a, const char* n, const char* r) { s_assemblies = a; s_native = n; s_resources = r; }
static void OnError(const char* m) { s_error += m; }

static void Write(const std::string& path, const std::string& text)
{
    FILE* f = fopen(path.c_str(), "wb");
    fwrite(text.data(), 1, text.size(), f);
    fclose(f);
}

static int Resolve(const std::string& path)
{
    s_assemblies = s_native = s_resources = s_error = "";
    auto resolve = (ResolveFn)HostPolicyResolveDllImport("corehost_resolve_component_dependencies");
    return resolve(path.c_str(), OnResult);
}

static bool Has(const std::string& list, const std::string& item)
{
    return (":" + list + ":").find(":" + item + ":") != std::string::npos;
}

static void TestResolver(const std::string& root)
{
    EXPECT(HostPolicyResolveDllImport("corehost_resolve_component_dependencies") != nullptr);
    EXPECT(HostPolicyResolveDllImport("corehost_set_error_writer") != nullptr);
    EXPECT(HostPolicyResolveDllImport("corehost_main") == nullptr);
    ((SetErrFn)HostPolicyResolveDllImport("corehost_set_error_writer"))(OnError);

    // Published plugin: project dependency, package dependency, contract excluded, RID-specific asset, native asset.
    std::string p = root + "/plugin";
    mkdir(p.c_str(), 0755);
    mkdir((p + "/runtimes").c_str(), 0755);
    mkdir((p + "/runtimes/unix").c_str(), 0755);
    mkdir((p + "/runtimes/unix/lib").c_str(), 0755);
    for (const char* f : {"/Plugin.dll", "/Dep.dll", "/Pkg.dll", "/runtimes/unix/lib/Ridded.dll"})
        Write(p + f, "MZ");
    Write(p + "/Plugin.deps.json", "\xEF\xBB\xBF{\n"
        "  \"runtimeTarget\": {\"name\": \".NETCoreApp,Version=v10.0\", \"signature\": \"\"},\n"
        "  \"targets\": {\".NETCoreApp,Version=v10.0\": {\n"
        "    \"Plugin/1.0.0\": {\"dependencies\": {\"Dep\": \"1.0.0\", \"Contracts\": \"1.0.0\"}, \"runtime\": {\"Plugin.dll\": {}},\n"
        "                      \"resources\": {\"de/Plugin.resources.dll\": {\"locale\": \"de\"}}},\n"
        "    \"Dep/1.0.0\": {\"runtime\": {\"Dep.dll\": {\"assemblyVersion\": \"1.0.0.0\", \"fileVersion\": \"1.0.0.0\"}}},\n"
        "    \"Pkg/2.0.0\": {\"runtime\": {\"lib/netstandard2.0/Pkg.dll\": {}},\n"
        "                   \"runtimeTargets\": {\"runtimes/unix/lib/Ridded.dll\": {\"rid\": \"unix\", \"assetType\": \"runtime\"},\n"
        "                                       \"runtimes/win/lib/WinOnly.dll\": {\"rid\": \"win\", \"assetType\": \"runtime\"},\n"
        "                                       \"runtimes/freebsd-x64/native/libz.so\": {\"rid\": \"freebsd-x64\", \"assetType\": \"native\"}}},\n"
        "    \"Contracts/1.0.0\": {}\n"
        "  }, \".NETCoreApp,Version=v10.0/other\": {\"X/1.0.0\": {\"runtime\": {\"NotThere.dll\": {}}}}},\n"
        "  \"libraries\": {\"Plugin/1.0.0\": {\"type\": \"project\", \"serviceable\": false, \"sha512\": \"\"}}\n"
        "}\n");
    EXPECT(Resolve(p + "/Plugin.dll") == 0);
    EXPECT(s_assemblies.compare(0, p.size() + 11, p + "/Plugin.dll") == 0); // the component itself first
    EXPECT(Has(s_assemblies, p + "/Dep.dll"));
    EXPECT(Has(s_assemblies, p + "/Pkg.dll"));
    EXPECT(Has(s_assemblies, p + "/runtimes/unix/lib/Ridded.dll"));
    EXPECT(s_assemblies.find("WinOnly") == std::string::npos);
    EXPECT(s_assemblies.find("Contracts") == std::string::npos);
    EXPECT(s_assemblies.find("NotThere") == std::string::npos); // only the first target counts
    EXPECT(Has(s_native, p));
    EXPECT(Has(s_native, p + "/runtimes/freebsd-x64/native"));
    EXPECT(s_resources == p);
    EXPECT(s_error.empty());

    // A runtime asset missing on disk is an error, as in hostpolicy.
    std::string b = root + "/broken";
    mkdir(b.c_str(), 0755);
    Write(b + "/Broken.dll", "MZ");
    Write(b + "/Broken.deps.json", "{\"targets\": {\"t\": {\"Broken/1.0.0\": {\"runtime\": {\"Broken.dll\": {}}}, \"Gone/1.0.0\": {\"runtime\": {\"Gone.dll\": {}}}}}}");
    EXPECT(Resolve(b + "/Broken.dll") == (int)0x8000808C);
    EXPECT(s_error.find("Gone.dll") != std::string::npos);

    // Malformed .deps.json.
    Write(b + "/Broken.deps.json", "{\"targets\": {\"t\": {\"Broken/1.0.0\": {\"runtime\": ");
    EXPECT(Resolve(b + "/Broken.dll") == (int)0x8000808C);

    // No .deps.json: every assembly in the folder.
    std::string n = root + "/nodeps";
    mkdir(n.c_str(), 0755);
    Write(n + "/A.dll", "MZ");
    Write(n + "/B.dll", "MZ");
    Write(n + "/notes.txt", "x");
    EXPECT(Resolve(n + "/A.dll") == 0);
    EXPECT(Has(s_assemblies, n + "/A.dll") && Has(s_assemblies, n + "/B.dll"));
    EXPECT(s_assemblies.find("notes") == std::string::npos);

    // Missing component.
    EXPECT(Resolve(root + "/none/X.dll") == (int)0x80008081);
    EXPECT(!s_error.empty());
}

static PropertyList ReadConfig(const std::string& root, const std::string& json, bool& ok)
{
    std::string path = root + "/app.runtimeconfig.json";
    Write(path, json);
    PropertyList props;
    std::string error;
    ok = ReadRuntimeConfigProperties(path, props, error);
    return props;
}

static std::string Get(const PropertyList& props, const std::string& key)
{
    for (const auto& kv : props)
        if (kv.first == key)
            return kv.second;
    return "<missing>";
}

static void TestRuntimeConfig(const std::string& root)
{
    bool ok;
    PropertyList props = ReadConfig(root,
        "\xEF\xBB\xBF{\"runtimeOptions\": {\"tfm\": \"net10.0\", \"frameworks\": [{\"name\": \"x\"}], \"configProperties\": {\n"
        "  \"System.Globalization.Invariant\": true, \"Null\": null, \"Nested\": {\"a\": [1, [2, {}]]}, \"Num\": 12.5,\n"
        "  \"Emoji\": \"\\ud83d\\ude00\", \"Esc\": \"a\\\"b\\\\c\\u00e9\"}}}", ok);
    EXPECT(ok);
    EXPECT(Get(props, "System.Globalization.Invariant") == "true");
    EXPECT(Get(props, "Null") == "<missing>");
    EXPECT(Get(props, "Nested") == "<missing>");
    EXPECT(Get(props, "Num") == "12.5");
    EXPECT(Get(props, "Emoji") == "\xF0\x9F\x98\x80");
    EXPECT(Get(props, "Esc") == "a\"b\\c\xC3\xA9");

    std::string deep = "{\"runtimeOptions\": {\"configProperties\": {\"Deep\": ";
    for (int i = 0; i < 100; i++) deep += "[";
    for (int i = 0; i < 100; i++) deep += "]";
    deep += "}}}";
    ReadConfig(root, deep, ok);
    EXPECT(!ok); // rejected, not a stack overflow

    ReadConfig(root, "{\"runtimeOptions\": {\"configProperties\": {\"Bad\": \"\\uZZZZ\"}}}", ok);
    EXPECT(!ok);

    PropertyList missing;
    std::string error;
    EXPECT(ReadRuntimeConfigProperties(root + "/does-not-exist.json", missing, error) && missing.empty());

    PropertyList list;
    SetProperty(list, "A", "1");
    SetProperty(list, "A", "2");
    EXPECT(list.size() == 1 && list[0].second == "2");
}

int main()
{
    char tmpl[] = "/tmp/hosttests.XXXXXX";
    std::string root = mkdtemp(tmpl);
    TestResolver(root);
    TestRuntimeConfig(root);
    printf(s_failures == 0 ? "hosttests: all passed\n" : "hosttests: %d failure(s)\n", s_failures);
    return s_failures == 0 ? 0 : 1;
}
