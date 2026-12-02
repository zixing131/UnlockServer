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
    auto testName = L"Local\\UnlockServer.ProtocolTest." + std::to_wstring(GetCurrentProcessId());
    return CreateEventW(sa, manual, initial, name ? testName.c_str() : nullptr);
}
static DWORD TestConsoleId() { return testConsole; }
static HRESULT TestKnownFolderPath(REFKNOWNFOLDERID folder, DWORD, HANDLE, PWSTR* path)
{
    return IsEqualGUID(folder, FOLDERID_ProgramData) ? SHStrDupW(testRoot.c_str(), path) : E_INVALIDARG;
}
#define CreateFileW TestCreateFile
#define DeleteFileW TestDeleteFile
#define CreateEventW TestCreateEvent
#define WTSGetActiveConsoleSessionId TestConsoleId
#define SHGetKnownFolderPath TestKnownFolderPath
#include "../../UnlockServer.Provider/Provider.cpp"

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
        cred->ReportResult((NTSTATUS)0xC000006D, 0, &text, &icon);
        Check(Read(Paths().result) == std::to_string(token) + "|fail", "failed authentication acknowledges original token");
        if (text) CoTaskMemFree(text);
        token = NowDotNetTicks(); Request(token);
        cred->GetSerialization(&response, &data, &text, &icon);
        SecureZeroMemory(data.rgbSerialization, data.cbSerialization);
        CoTaskMemFree(data.rgbSerialization);
        cred->ReportResult(0, 0, &text, &icon);
        Check(Read(Paths().result) == std::to_string(token) + "|ok", "successful authentication acknowledges original token");
        cred->Release();
        CheckAccountAssociation();
        printf("Provider protocol tests passed without calling Windows logon.\n");
        return 0;
    }
    catch (const std::exception& e) { fprintf(stderr, "%s\n", e.what()); return 1; }
}
