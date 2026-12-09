#include <windows.h>
#include <TlHelp32.h>

typedef VOID(WINAPI* SERVICEMAIN)(DWORD, LPTSTR*);
typedef VOID(WINAPI* SVCHOSTPUSHSERVICEGLOBALS)(VOID*);

static HMODULE g_termsrv;
static SERVICEMAIN g_serviceMain;
static SVCHOSTPUSHSERVICEGLOBALS g_pushServiceGlobals;

extern void patch(HMODULE hMod);

static void appendNumber(char*& cursor, DWORD value) {
    char digits[10];
    int count = 0;
    do {
        digits[count++] = static_cast<char>('0' + (value % 10));
        value /= 10;
    } while (value && count < 10);
    while (count) *cursor++ = digits[--count];
}

static void debugLog(const char* message, DWORD value) {
    char line[192];
    char* cursor = line;
    for (const char* source = message; *source && cursor < line + sizeof(line) - 24; ++source) *cursor++ = *source;
    if (value != 0xffffffff) {
        *cursor++ = '=';
        appendNumber(cursor, value);
    }
    *cursor++ = '\r';
    *cursor++ = '\n';
    const HANDLE file = CreateFileW(L"\\\\?\\C:\\Windows\\Temp\\backdesk-termsvc-mediation-debug.log",
                                    FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                    OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return;
    LARGE_INTEGER zero{};
    SetFilePointerEx(file, zero, nullptr, FILE_END);
    DWORD written = 0;
    WriteFile(file, line, static_cast<DWORD>(cursor - line), &written, nullptr);
    CloseHandle(file);
}

namespace {
constexpr DWORD maxThreads = 256;

struct ThreadStateGuard {
    HANDLE threads[maxThreads]{};
    DWORD count{};

    ThreadStateGuard() {
        const auto currentThread = GetCurrentThreadId();
        const auto currentProcess = GetCurrentProcessId();
        const auto snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snapshot == INVALID_HANDLE_VALUE) return;
        THREADENTRY32 entry{sizeof(entry)};
        if (Thread32First(snapshot, &entry)) {
            do {
                if (entry.th32ThreadID == currentThread || entry.th32OwnerProcessID != currentProcess || count == maxThreads) continue;
                const auto thread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, entry.th32ThreadID);
                if (!thread) continue;
                if (SuspendThread(thread) == static_cast<DWORD>(-1)) CloseHandle(thread);
                else threads[count++] = thread;
            } while (Thread32Next(snapshot, &entry));
        }
        CloseHandle(snapshot);
    }

    ~ThreadStateGuard() {
        for (DWORD index = 0; index < count; ++index) {
            ResumeThread(threads[index]);
            CloseHandle(threads[index]);
        }
    }
};
}

extern "C" VOID WINAPI ServiceMain(DWORD argc, LPTSTR* argv) {
    g_serviceMain(argc, argv);
}

extern "C" VOID WINAPI SvchostPushServiceGlobals(void* globals) {
    g_pushServiceGlobals(globals);
}

BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        debugLog("backdesk mediation attach pid", GetCurrentProcessId());
        g_termsrv = LoadLibraryExW(L"termsrv.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!g_termsrv) {
            debugLog("backdesk mediation load termsrv error", GetLastError());
            return FALSE;
        }
        g_serviceMain = reinterpret_cast<SERVICEMAIN>(GetProcAddress(g_termsrv, "ServiceMain"));
        g_pushServiceGlobals = reinterpret_cast<SVCHOSTPUSHSERVICEGLOBALS>(GetProcAddress(g_termsrv, "SvchostPushServiceGlobals"));
        if (!g_serviceMain || !g_pushServiceGlobals) {
            debugLog("backdesk mediation export error", GetLastError());
            FreeLibrary(g_termsrv);
            g_termsrv = nullptr;
            return FALSE;
        }
        {
            ThreadStateGuard guard;
            patch(g_termsrv);
        }
        debugLog("backdesk mediation patch complete", 0xffffffff);
    } else if (reason == DLL_PROCESS_DETACH && g_termsrv) {
        FreeLibrary(g_termsrv);
        g_termsrv = nullptr;
    }
    return TRUE;
}
