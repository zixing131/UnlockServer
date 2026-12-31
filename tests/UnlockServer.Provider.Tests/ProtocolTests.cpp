#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <string>
#include <cstdio>
#include <stdexcept>

// 将实际 Provider 的文件与事件操作重定向到临时目录，绝不接触已安装组件、
// 用户凭据或 LogonUI；认证结果由测试显式调用 ReportResult 注入。
static std::wstring testRoot;
static DWORD testConsole = 0xFFFFFFFF;
static bool failStopEvent = false;
static bool failWorkerStart = false;
static LONG failWorkerWait = 0;
static LONG mouseEvents = 0;
static LONG keyboardDismisses = 0;
static ULONGLONG testUptime = 0;
static ULONGLONG testFileTime = 0;
static int workerStarts = 0;
static HANDLE testWorker = nullptr;
static std::wstring Redirect(const wchar_t* path)
{
    const wchar_t* name = wcsrchr(path, L'\\');
    return testRoot + L"\\" + (name ? name + 1 : path);
}
static HANDLE TestCreateFile(const wchar_t* path, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES sa,
    DWORD disposition, DWORD flags, HANDLE templateFile)
{
    return CreateFileW(Redirect(path).c_str(), access, share, sa, disposition, flags, templateFile);
}
static BOOL TestDeleteFile(const wchar_t* path) { return DeleteFileW(Redirect(path).c_str()); }
static HANDLE TestCreateEvent(LPSECURITY_ATTRIBUTES sa, BOOL manual, BOOL initial, const wchar_t* name)
{
    if (!name && failStopEvent)
    {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return nullptr;
    }
    auto testName = L"Local\\UnlockServer.ProtocolTest." + std::to_wstring(GetCurrentProcessId());
    return CreateEventW(sa, manual, initial, name ? testName.c_str() : nullptr);
}
static HANDLE TestCreateThread(LPSECURITY_ATTRIBUTES security, SIZE_T stackSize, LPTHREAD_START_ROUTINE start,
    LPVOID argument, DWORD flags, LPDWORD id)
{
    ++workerStarts;
    if (failWorkerStart)
    {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return nullptr;
    }
    HANDLE thread = CreateThread(security, stackSize, start, argument, flags, id);
    if (thread)
        DuplicateHandle(GetCurrentProcess(), thread, GetCurrentProcess(), &testWorker, 0, FALSE, DUPLICATE_SAME_ACCESS);
    return thread;
}
static DWORD TestWait(DWORD count, const HANDLE* handles, BOOL waitAll, DWORD timeout)
{
    if (InterlockedExchange(&failWorkerWait, 0))
        return WAIT_FAILED;
    return WaitForMultipleObjects(count, handles, waitAll, timeout);
}
// Worker notification tests must never touch the real lock desktop or send input.
static HDESK TestOpenInputDesktop(DWORD, BOOL, ACCESS_MASK) { return nullptr; }
static HDESK TestOpenDesktop(LPCWSTR, DWORD, BOOL, ACCESS_MASK) { return nullptr; }
static BOOL TestEnumWindows(WNDENUMPROC, LPARAM) { return TRUE; }
static BOOL TestEnumDesktopWindows(HDESK, WNDENUMPROC, LPARAM) { return TRUE; }
static UINT TestSendInput(UINT count, LPINPUT input, int)
{
    for (UINT i = 0; i < count; ++i)
    {
        if (input[i].type == INPUT_MOUSE)
            InterlockedIncrement(&mouseEvents);
        else if (input[i].type == INPUT_KEYBOARD && (input[i].ki.dwFlags & KEYEVENTF_KEYUP) == 0)
            InterlockedIncrement(&keyboardDismisses);
    }
    return count;
}
static EXECUTION_STATE TestSetThreadExecutionState(EXECUTION_STATE) { return ES_CONTINUOUS; }
static DWORD TestConsoleId() { return testConsole; }
static ULONGLONG TestTickCount64() { return testUptime ? testUptime : GetTickCount64(); }
static void TestSystemTimeAsFileTime(FILETIME* time)
{
    if (!testFileTime)
    {
        GetSystemTimeAsFileTime(time);
        return;
    }
    ULARGE_INTEGER ticks;
    ticks.QuadPart = testFileTime;
    time->dwLowDateTime = ticks.LowPart;
    time->dwHighDateTime = ticks.HighPart;
}
static HRESULT TestKnownFolderPath(REFKNOWNFOLDERID folder, DWORD, HANDLE, PWSTR* path)
{
    return IsEqualGUID(folder, FOLDERID_ProgramData) ? SHStrDupW(testRoot.c_str(), path) : E_INVALIDARG;
}
#define CreateFileW TestCreateFile
#define DeleteFileW TestDeleteFile
#define CreateEventW TestCreateEvent
#define CreateThread TestCreateThread
#define WaitForMultipleObjects TestWait
#define OpenInputDesktop TestOpenInputDesktop
#define OpenDesktopW TestOpenDesktop
#define EnumWindows TestEnumWindows
#define EnumDesktopWindows TestEnumDesktopWindows
#define SendInput TestSendInput
#define SetThreadExecutionState TestSetThreadExecutionState
#define WTSGetActiveConsoleSessionId TestConsoleId
#define GetTickCount64 TestTickCount64
#define GetSystemTimeAsFileTime TestSystemTimeAsFileTime
#define SHGetKnownFolderPath TestKnownFolderPath
#include "../../UnlockServer.Provider/Provider.cpp"
#undef GetTickCount64
#undef GetSystemTimeAsFileTime

static void Check(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
    printf("PASS %s\n", message);
}
static void Request(unsigned long long ticks)
{
    char raw[64]; sprintf_s(raw, "%llu", ticks);
    Check(WriteTextFile(Paths().request.c_str(), raw), "write isolated request");
}
static std::string Read(const std::wstring& path)
{
    char raw[128] = {};
    ReadUtf8File(path.c_str(), raw, sizeof(raw));
    return raw;
}

static void CheckClickRetryTimeout()
{
    testConsole = CurrentSessionId();
    testUptime = 10000;
    Check(WriteNowFile() && HintCode() == 3, "first click records its own waiting start");
    auto first = Read(Paths().hint);
    testUptime = 34000;
    Check(WriteNowFile(), "retry publishes a second click");
    auto retry = Read(Paths().hint);
    auto click = Read(Paths().now);
    auto separator = click.find('|');
    Check(retry.find("waiting|34000|{") == 0 && retry != first && separator != std::string::npos &&
        retry == "waiting|34000|" + click.substr(separator + 1),
        "retry has a new identifier shared by its request and waiting state");
    testUptime = 35000;
    Check(HintCode() == 3, "first click deadline does not expire the retry");
    testUptime = 58999;
    Check(HintCode() == 3, "retry stays waiting for its full timeout");
    testUptime = 59000;
    Check(HintCode() == 4 && Read(Paths().hint) == retry,
        "retry times out at its own deadline without rewriting the hint file");
    testUptime = 0;
    DeleteFileW(Paths().hint.c_str());
    DeleteFileW(Paths().now.c_str());
}

static void CheckCountdownLastSecond()
{
    testFileTime = 100000000;
    const auto expiry = std::to_string(NowDotNetTicks() + 9000000);
    Check(WriteTextFile(Paths().warning.c_str(), expiry.c_str()), "write isolated subsecond countdown");
    int seconds = 0;
    Check(GetWarnRemain(&seconds) && seconds == 1, "countdown remains visible during its final second");
    testFileTime += 9000000;
    Check(!GetWarnRemain(&seconds) && seconds == 0, "countdown disappears at expiry");

    const auto tagged = std::to_string(NowDotNetTicks() + 20000000) + "|10000|12000";
    Check(WriteTextFile(Paths().warning.c_str(), tagged.c_str()), "write isolated monotonic countdown");
    testUptime = 10500;
    testFileTime += 36000000000;
    Check(GetWarnRemain(&seconds) && seconds == 2, "a wall clock jump forward cannot expire a countdown");
    testFileTime = 100000000;
    testUptime = 11999;
    Check(GetWarnRemain(&seconds) && seconds == 1, "a wall clock jump backward cannot extend a countdown");
    testUptime = 12000;
    Check(!GetWarnRemain(&seconds) && seconds == 0, "a monotonic countdown expires on schedule");
    testUptime = 9999;
    Check(!GetWarnRemain(&seconds), "a countdown created later in a previous uptime is ignored");
    testUptime = 0;
    testFileTime = 0;
    DeleteFileW(Paths().warning.c_str());
}

static void SaveDummyCredential(const char* username = "ProtocolTestUser")
{
    // This old-format record deliberately contains the other user's stale SID.
    std::string value = std::string(".\n") + username + "\nNotARealPassword\nS-1-5-21-1-2-3-1001";
    DATA_BLOB input = { static_cast<DWORD>(value.size()), (BYTE*)value.data() }, encrypted = {};
    Check(CryptProtectData(&input, nullptr, nullptr, nullptr, nullptr, CRYPTPROTECT_LOCAL_MACHINE, &encrypted) != FALSE,
        "protect synthetic test data");
    HANDLE file = TestCreateFile(Paths().credential.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    DWORD written = 0;
    bool ok = file != INVALID_HANDLE_VALUE && WriteFile(file, encrypted.pbData, encrypted.cbData, &written, nullptr);
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    LocalFree(encrypted.pbData);
    Check(ok, "save synthetic credentials only in temp directory");
}

class TestUser : public ICredentialProviderUser
{
public:
    TestUser(const wchar_t* username, const wchar_t* sid) : _name(QualifiedAccount(L".", username)), _sid(sid) {}
    IFACEMETHODIMP QueryInterface(REFIID, void**) { return E_NOINTERFACE; }
    IFACEMETHODIMP_(ULONG) AddRef() { return 1; }
    IFACEMETHODIMP_(ULONG) Release() { return 1; }
    IFACEMETHODIMP GetSid(LPWSTR* sid) { return SHStrDupW(_sid, sid); }
    IFACEMETHODIMP GetProviderID(GUID*) { return E_NOTIMPL; }
    IFACEMETHODIMP GetStringValue(REFPROPERTYKEY key, LPWSTR* value)
    {
        *value = nullptr;
        return IsEqualPropertyKey(key, PKEY_Identity_QualifiedUserName) ? SHStrDupW(_name.c_str(), value) : E_NOTIMPL;
    }
    IFACEMETHODIMP GetValue(REFPROPERTYKEY, PROPVARIANT*) { return E_NOTIMPL; }

private:
    std::wstring _name;
    const wchar_t* _sid;
};

class TestUserArray : public ICredentialProviderUserArray
{
public:
    TestUserArray(TestUser& first, TestUser* second) : _users{ &first, second } {}
    IFACEMETHODIMP QueryInterface(REFIID, void**) { return E_NOINTERFACE; }
    IFACEMETHODIMP_(ULONG) AddRef() { return 1; }
    IFACEMETHODIMP_(ULONG) Release() { return 1; }
    IFACEMETHODIMP SetProviderFilter(REFGUID) { return E_NOTIMPL; }
    IFACEMETHODIMP GetAccountOptions(CREDENTIAL_PROVIDER_ACCOUNT_OPTIONS*) { return E_NOTIMPL; }
    IFACEMETHODIMP GetCount(DWORD* count) { *count = _users[1] ? 2 : 1; return S_OK; }
    IFACEMETHODIMP GetAt(DWORD index, ICredentialProviderUser** user)
    {
        *user = index < ARRAYSIZE(_users) ? _users[index] : nullptr;
        return *user ? S_OK : E_INVALIDARG;
    }

private:
    TestUser* _users[2];
};

static void CheckAccountAssociation()
{
    TestUser other(L"OtherSyntheticUser", L"S-1-5-21-1-2-3-1001");
    const wchar_t* configuredSid = L"S-1-5-21-1-2-3-1002";
    TestUser configured(L"ProtocolTestUser", configuredSid);
    TestUserArray both(other, &configured);
    auto* provider = new UnlockProvider();
    Check(SUCCEEDED(provider->SetUsageScenario(CPUS_UNLOCK_WORKSTATION, 0)), "create test provider");
    provider->SetUserArray(&both);
    ICredentialProviderCredential* credential = nullptr;
    Check(SUCCEEDED(provider->GetCredentialAt(0, &credential)), "configured account has a credential tile");
    ICredentialProviderCredential2* tile = nullptr;
    Check(SUCCEEDED(credential->QueryInterface(IID_ICredentialProviderCredential2, (void**)&tile)),
        "credential exposes account association");
    PWSTR sid = nullptr;
    Check(SUCCEEDED(tile->GetUserSid(&sid)) && sid && wcscmp(sid, configuredSid) == 0,
        "tile matches configured account even when another user is first and the stored SID is stale");
    CoTaskMemFree(sid);

    auto token = NowDotNetTicks();
    Request(token);
    CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE response;
    CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION data = {};
    CREDENTIAL_PROVIDER_STATUS_ICON icon;
    PWSTR text = nullptr;
    tile->GetSerialization(&response, &data, &text, &icon);
    Check(response == CPGSR_RETURN_CREDENTIAL_FINISHED && data.rgbSerialization,
        "a matching account can serialize the existing authorized request");
    SecureZeroMemory(data.rgbSerialization, data.cbSerialization);
    CoTaskMemFree(data.rgbSerialization);
    tile->ReportResult(0, 0, &text, &icon);

    SaveDummyCredential("OtherSyntheticUser");
    token = NowDotNetTicks();
    Request(token);
    tile->GetSerialization(&response, &data, &text, &icon);
    Check(!data.rgbSerialization && Read(Paths().result) == std::to_string(token) + "|fail",
        "a configuration change cannot reuse a tile associated with a different account");
    CoTaskMemFree(text);

    SaveDummyCredential();
    TestUserArray otherOnly(other, nullptr);
    provider->SetUserArray(&otherOnly);
    DWORD count = 1, selected = 0;
    BOOL autoLogon = TRUE;
    provider->GetCredentialCount(&count, &selected, &autoLogon);
    Check(count == 0 && !autoLogon, "no tile is offered for an unrelated listed account");
    tile->Release();
    credential->Release();
    provider->Release();
}

class TestProviderEvents : public ICredentialProviderEvents
{
public:
    explicit TestProviderEvents(UnlockProvider& provider) : _provider(provider) {}
    IFACEMETHODIMP QueryInterface(REFIID, void**) { return E_NOINTERFACE; }
    IFACEMETHODIMP_(ULONG) AddRef() { return ++references; }
    IFACEMETHODIMP_(ULONG) Release() { return --references; }
    IFACEMETHODIMP CredentialsChanged(UINT_PTR context)
    {
        ++calls;
        thread = GetCurrentThreadId();
        cookie = context;
        if (stopOnCallback) _provider.UnAdvise();
        return S_OK;
    }

    ULONG references = 1;
    int calls = 0;
    DWORD thread = 0;
    UINT_PTR cookie = 0;
    bool stopOnCallback = true;

private:
    UnlockProvider& _provider;
};

static void CheckWorkerExited(const char* message)
{
    Check(testWorker && WaitForSingleObject(testWorker, 3000) == WAIT_OBJECT_0, message);
    CloseHandle(testWorker);
    testWorker = nullptr;
}

static void WaitForCallbacks(const TestProviderEvents& events, int count)
{
    auto deadline = GetTickCount64() + 3000;
    while (events.calls < count && GetTickCount64() < deadline)
    {
        MSG message;
        while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
            DispatchMessageW(&message);
        if (events.calls < count) MsgWaitForMultipleObjects(0, nullptr, FALSE, 50, QS_ALLINPUT);
    }
}

static void CheckWatcherOwnership()
{
    auto* provider = new UnlockProvider();
    Check(SUCCEEDED(provider->SetUsageScenario(CPUS_LOGON, 0)), "create provider for watcher tests");
    TestProviderEvents events(*provider);

    failStopEvent = true;
    HRESULT result = provider->Advise(&events, 42);
    failStopEvent = false;
    Check(FAILED(result) && workerStarts == 0 && events.references == 1,
        "stop event failure prevents worker creation and releases the callback");

    failWorkerStart = true;
    result = provider->Advise(&events, 42);
    failWorkerStart = false;
    Check(FAILED(result) && workerStarts == 1 && events.references == 1,
        "thread creation failure releases the callback and permits another Advise");

    InterlockedExchange(&failWorkerWait, 1);
    Check(SUCCEEDED(provider->Advise(&events, 42)), "watcher can start after setup failures");
    CheckWorkerExited("failed wait exits the worker instead of spinning");
    provider->UnAdvise();
    Check(events.references == 1, "failed wait leaves callback lifetime under Advise ownership");

    Check(SUCCEEDED(provider->Advise(&events, 42)), "start watcher with a valid stop event");
    char warning[64];
    sprintf_s(warning, "%llu", NowDotNetTicks() + 8ULL * 10000000ULL);
    Check(WriteTextFile(Paths().warning.c_str(), warning), "write isolated countdown notification");
    DWORD ownerThread = GetCurrentThreadId();
    WaitForCallbacks(events, 1);
    Check(events.calls == 1 && events.thread == ownerThread && events.cookie == 42 && events.references == 1,
        "watcher callback runs on the Advise thread and survives reentrant UnAdvise");
    CheckWorkerExited("reentrant UnAdvise stops the independent worker");
    MSG pending;
    while (PeekMessageW(&pending, nullptr, 0, 0, PM_REMOVE))
        DispatchMessageW(&pending);
    Check(events.calls == 1, "queued watcher messages cannot notify a detached callback");
    DeleteFileW(Paths().warning.c_str());

    events.calls = 0;
    events.stopOnCallback = false;
    InterlockedExchange(&mouseEvents, 0);
    InterlockedExchange(&keyboardDismisses, 0);
    Check(SUCCEEDED(provider->Advise(&events, 42)), "watcher can restart after reentrant UnAdvise");
    Request(NowDotNetTicks());
    WaitForCallbacks(events, 3);
    provider->UnAdvise();
    CheckWorkerExited("regular UnAdvise stops the independent worker");
    Check(events.calls >= 2 &&
        InterlockedCompareExchange(&mouseEvents, 0, 0) == 0 &&
        InterlockedCompareExchange(&keyboardDismisses, 0, 0) == 1,
        "pending request notifies immediately without mouse swipe and sends one keyboard dismiss fallback");
    DeleteFileW(Paths().request.c_str());
    provider->Release();
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 2) return 2;
    testRoot = argv[1];
    CreateDirectoryW(testRoot.c_str(), nullptr);
    try
    {
        testConsole = CurrentSessionId();
        const auto appData = testRoot + L"\\UnlockServer\\";
        Check(Paths().credential == appData + L"local.cred" && Paths().log == appData + L"provider.log" &&
            Paths().request.find(appData) == 0 && Paths().result.find(appData) == 0,
            "credential, log and session protocol use the resolved ProgramData folder");
        Check(Paths().request.find(L"unlock." + std::to_wstring(CurrentSessionId()) + L".req") != std::wstring::npos,
            "Provider path includes its own session");
        Check(WriteNowFile() && !Read(Paths().now).empty(), "console click writes session-scoped request");
        Check(HintCode() == 3, "console click shows waiting state");
        DeleteFileW(Paths().now.c_str());
        testConsole = CurrentSessionId() + 10;
        Check(!WriteNowFile() && Read(Paths().now).empty(), "remote lock screen cannot request console login");
        CheckClickRetryTimeout();
        CheckCountdownLastSecond();

        auto* cred = new UnlockCredential();
        cred->RuntimeClassInitialize(CPUS_LOGON);
        CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE response;
        CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION data = {};
        PWSTR text = nullptr;
        CREDENTIAL_PROVIDER_STATUS_ICON icon;
        cred->GetSerialization(&response, &data, &text, &icon);
        Check(response == CPGSR_NO_CREDENTIAL_NOT_FINISHED && !data.rgbSerialization,
            "selecting tile without Bluetooth-authorized request submits nothing");
        Request(NowDotNetTicks() - 21ULL * 10000000ULL);
        Check(!IsUnlockRequested(), "expired requests rejected");
        Request(NowDotNetTicks() + 10ULL * 10000000ULL);
        Check(!IsUnlockRequested(), "future requests rejected");

        SaveDummyCredential();
        auto token = NowDotNetTicks(); Request(token);
        cred->GetSerialization(&response, &data, &text, &icon);
        Check(response == CPGSR_RETURN_CREDENTIAL_FINISHED && data.rgbSerialization,
            "fresh authorized request serializes synthetic credentials");
        SecureZeroMemory(data.rgbSerialization, data.cbSerialization);
        CoTaskMemFree(data.rgbSerialization);
        Check(Read(Paths().request).empty() && Read(Paths().result) == std::to_string(token) + "|submitted",
            "serialization consumes request but does not report authentication success");
        Check(WriteNowFile(), "new click is recorded while the previous authentication finishes");
        const auto newestHint = Read(Paths().hint);
        cred->ReportResult((NTSTATUS)0xC000006D, 0, &text, &icon);
        Check(Read(Paths().result) == std::to_string(token) + "|fail", "failed authentication acknowledges original token");
        Check(Read(Paths().hint) == newestHint && HintCode() == 3,
            "late native authentication failure preserves the newer click's waiting state");
        DeleteFileW(Paths().hint.c_str());
        DeleteFileW(Paths().now.c_str());
        if (text) CoTaskMemFree(text);
        token = NowDotNetTicks(); Request(token);
        cred->GetSerialization(&response, &data, &text, &icon);
        SecureZeroMemory(data.rgbSerialization, data.cbSerialization);
        CoTaskMemFree(data.rgbSerialization);
        cred->ReportResult(0, 0, &text, &icon);
        Check(Read(Paths().result) == std::to_string(token) + "|ok", "successful authentication acknowledges original token");
        cred->Release();
        CheckAccountAssociation();
        CheckWatcherOwnership();
        printf("Provider protocol tests passed without calling Windows logon.\n");
        return 0;
    }
    catch (const std::exception& e) { fprintf(stderr, "%s\n", e.what()); return 1; }
}
