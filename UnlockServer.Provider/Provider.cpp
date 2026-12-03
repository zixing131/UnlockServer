#define WIN32_LEAN_AND_MEAN
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <commctrl.h>
#include <dpapi.h>
#include <credentialprovider.h>
#include <ntsecapi.h>
#include <propkey.h>
#include <sddl.h>
#include <shlobj.h>
#include <strsafe.h>
#include <shlguid.h>
#include <shlwapi.h>
#include <algorithm>
#include <charconv>
#include <climits>
#include <memory>
#include <new>
#include <string>
#include <vector>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "credui.lib")
#pragma comment(lib, "secur32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "uuid.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")

static HMODULE g_hModule = nullptr;
static LONG g_dllRef = 0;

static const GUID CLSID_UnlockServerProvider =
{ 0xa31e8c27, 0x9b14, 0x4f6d, { 0x8e, 0x52, 0x1c, 0x7a, 0x9d, 0x04, 0xe6, 0xb3 } };

static const wchar_t kProviderKey[] =
    L"Software\\Microsoft\\Windows\\CurrentVersion\\Authentication\\Credential Providers\\{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}";
static const wchar_t kEventName[] = L"Global\\UnlockServer.UnlockPulse";
static DWORD CurrentSessionId()
{
    DWORD id = 0xFFFFFFFF;
    ProcessIdToSessionId(GetCurrentProcessId(), &id);
    return id;
}

struct ProviderPaths
{
    std::wstring credential, request, warning, cancel, now, hint, result, log;

    ProviderPaths()
    {
        PWSTR programData = nullptr;
        HRESULT hr = SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &programData);
        std::wstring directory = SUCCEEDED(hr) && programData ? programData : L"";
        CoTaskMemFree(programData);
        if (directory.empty()) return;

        directory += L"\\UnlockServer\\";
        // Every LogonUI reads only its own session's request and feedback.
        const auto session = directory + L"unlock." + std::to_wstring(CurrentSessionId()) + L".";
        credential = directory + L"local.cred";
        log = directory + L"provider.log";
        request = session + L"req";
        warning = session + L"warn";
        cancel = session + L"cancel";
        now = session + L"now";
        hint = session + L"hint";
        result = session + L"result";
    }
};

static const ProviderPaths& Paths()
{
    // Shell folder lookup must run outside DllMain's loader lock.
    static const ProviderPaths paths;
    return paths;
}

enum FieldId { FID_TILE = 0, FID_TITLE = 1, FID_SUBTITLE = 2, FID_UNLOCK_NOW = 3, FID_CANCEL = 4, FID_COUNT = 5 };

static HBITMAP CreateTileBitmap()
{
    const int W = 128;
    const int H = 128;
    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = W;
    bmi.bmiHeader.biHeight = -H;
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    HDC screen = GetDC(nullptr);
    void* bits = nullptr;
    HDC dc = CreateCompatibleDC(screen);
    HBITMAP bmp = CreateDIBSection(dc, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!bmp)
    {
        DeleteDC(dc);
        ReleaseDC(nullptr, screen);
        return nullptr;
    }

    HGDIOBJ old = SelectObject(dc, bmp);
    RECT rc = { 0, 0, W, H };
    HBRUSH bg = CreateSolidBrush(RGB(20, 92, 160));
    FillRect(dc, &rc, bg);
    DeleteObject(bg);

    HPEN pen = CreatePen(PS_SOLID, 10, RGB(255, 255, 255));
    HGDIOBJ oldPen = SelectObject(dc, pen);
    MoveToEx(dc, 64, 22, nullptr);
    LineTo(dc, 64, 106);
    MoveToEx(dc, 38, 46, nullptr);
    LineTo(dc, 64, 22);
    LineTo(dc, 90, 46);
    LineTo(dc, 64, 64);
    MoveToEx(dc, 38, 82, nullptr);
    LineTo(dc, 64, 106);
    LineTo(dc, 90, 82);
    LineTo(dc, 64, 64);
    SelectObject(dc, oldPen);
    DeleteObject(pen);

    SelectObject(dc, old);
    DeleteDC(dc);
    ReleaseDC(nullptr, screen);
    return bmp;
}

static void ProvLog(const char* msg)
{
    HANDLE h = CreateFileW(Paths().log.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return;
    SYSTEMTIME st;
    GetLocalTime(&st);
    char line[512];
    int n = sprintf_s(line, "%04d-%02d-%02d %02d:%02d:%02d %s\r\n",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, msg ? msg : "");
    if (n > 0)
    {
        DWORD w = 0;
        WriteFile(h, line, (DWORD)n, &w, nullptr);
    }
    CloseHandle(h);
}

static void SafeRelease(IUnknown** pp)
{
    if (pp && *pp)
    {
        auto* value = *pp;
        *pp = nullptr;
        value->Release();
    }
}

static HANDLE CreatePulseEvent()
{
    SECURITY_DESCRIPTOR sd;
    InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION);
    SetSecurityDescriptorDacl(&sd, TRUE, nullptr, FALSE);
    SECURITY_ATTRIBUTES sa = { sizeof(sa), &sd, FALSE };
    return CreateEventW(&sa, FALSE, FALSE, kEventName);
}

static bool ReadUtf8File(const wchar_t* path, char* buf, DWORD bufSize)
{
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD read = 0;
    BOOL ok = ReadFile(h, buf, bufSize - 1, &read, nullptr);
    CloseHandle(h);
    if (!ok) return false;
    buf[read] = 0;
    return read > 0;
}

static bool IsUnlockRequested(unsigned long long* token = nullptr)
{
    char raw[64] = {};
    if (!ReadUtf8File(Paths().request.c_str(), raw, sizeof(raw))) return false;
    unsigned long long ticks = 0;
    if (sscanf_s(raw, "%llu", &ticks) != 1 || ticks == 0) return false;

    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER now;
    now.LowPart = ft.dwLowDateTime;
    now.HighPart = ft.dwHighDateTime;
    const unsigned long long epochDiff = 504911232000000000ULL;
    unsigned long long nowTicks = now.QuadPart + epochDiff;
    if (nowTicks < ticks || nowTicks - ticks >= 20ULL * 10000000ULL) return false;
    if (token) *token = ticks;
    return true;
}

static unsigned long long NowDotNetTicks()
{
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER now;
    now.LowPart = ft.dwLowDateTime;
    now.HighPart = ft.dwHighDateTime;
    const unsigned long long epochDiff = 504911232000000000ULL;
    return now.QuadPart + epochDiff;
}

static bool GetWarnRemain(int* seconds)
{
    if (!seconds) return false;
    *seconds = 0;
    char raw[64] = {};
    if (!ReadUtf8File(Paths().warning.c_str(), raw, sizeof(raw))) return false;
    const auto end = raw + strlen(raw);
    const auto separator = strchr(raw, '|');
    unsigned long long deadline = 0;
    const auto legacyEnd = separator ? separator : end;
    const auto legacy = std::from_chars(raw, legacyEnd, deadline);
    if (legacy.ec != std::errc() || legacy.ptr != legacyEnd || !deadline) return false;

    unsigned long long now = 0;
    unsigned long long ticksPerSecond = 10000000;
    if (separator)
    {
        const auto deadlineSeparator = strchr(separator + 1, '|');
        if (!deadlineSeparator) return false;
        unsigned long long started = 0;
        const auto start = std::from_chars(separator + 1, deadlineSeparator, started);
        const auto expiry = std::from_chars(deadlineSeparator + 1, end, deadline);
        if (start.ec != std::errc() || start.ptr != deadlineSeparator ||
            expiry.ec != std::errc() || expiry.ptr != end) return false;
        now = GetTickCount64();
        if (now < started) return false;
        ticksPerSecond = 1000;
    }
    else
    {
        now = NowDotNetTicks();
    }
    if (now >= deadline) return false;
    *seconds = static_cast<int>((std::min)((deadline - now - 1) / ticksPerSecond + 1,
        static_cast<unsigned long long>(INT_MAX)));
    return true;
}

class InputDesktopAttachment
{
public:
    InputDesktopAttachment() : _original(GetThreadDesktop(GetCurrentThreadId()))
    {
        if (!_original) return;
        constexpr ACCESS_MASK access = DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP | GENERIC_ALL;
        _input = OpenInputDesktop(0, FALSE, access);
        if (!_input)
            _input = OpenDesktopW(L"Winlogon", 0, FALSE, access);
        if (_input && !SetThreadDesktop(_input))
        {
            CloseDesktop(_input);
            _input = nullptr;
        }
    }

    ~InputDesktopAttachment()
    {
        if (!_input) return;
        SetThreadDesktop(_original);
        CloseDesktop(_input);
    }

    InputDesktopAttachment(const InputDesktopAttachment&) = delete;
    InputDesktopAttachment& operator=(const InputDesktopAttachment&) = delete;

private:
    HDESK _original;
    HDESK _input = nullptr;
};

static void SendAbsMouse(int x, int y, DWORD extraFlags)
{
    int w = GetSystemMetrics(SM_CXSCREEN);
    int h = GetSystemMetrics(SM_CYSCREEN);
    if (w <= 0) w = 1920;
    if (h <= 0) h = 1080;
    INPUT in = {};
    in.type = INPUT_MOUSE;
    in.mi.dx = (LONG)((x * 65535LL) / w);
    in.mi.dy = (LONG)((y * 65535LL) / h);
    in.mi.dwFlags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE | extraFlags;
    SendInput(1, &in, sizeof(INPUT));
}

static BOOL CALLBACK EnumLockWnd(HWND hwnd, LPARAM lp)
{
    if (!IsWindowVisible(hwnd)) return TRUE;
    wchar_t cls[128] = {};
    wchar_t title[128] = {};
    GetClassNameW(hwnd, cls, 128);
    GetWindowTextW(hwnd, title, 128);
    bool hit = wcsstr(cls, L"LockScreen") != nullptr
        || wcsstr(cls, L"LockApp") != nullptr
        || _wcsicmp(cls, L"Windows.UI.Core.CoreWindow") == 0
        || wcsstr(title, L"Lock") != nullptr
        || wcsstr(title, L"锁屏") != nullptr;
    if (!hit) return TRUE;

    HWND* out = (HWND*)lp;
    if (out && !*out)
        *out = hwnd;

    RECT rc = {};
    GetWindowRect(hwnd, &rc);
    LPARAM pos = MAKELPARAM((rc.left + rc.right) / 2, (rc.top + rc.bottom) / 2);
    PostMessageW(hwnd, WM_LBUTTONDOWN, MK_LBUTTON, pos);
    PostMessageW(hwnd, WM_LBUTTONUP, 0, pos);
    PostMessageW(hwnd, WM_KEYDOWN, VK_SPACE, 0);
    PostMessageW(hwnd, WM_KEYUP, VK_SPACE, 0);
    return TRUE;
}

static void DismissLockWallpaper(HANDLE stop)
{
    if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return;
    InputDesktopAttachment desktop;

    HWND lockWnd = nullptr;
    EnumWindows(EnumLockWnd, (LPARAM)&lockWnd);
    HDESK desk = GetThreadDesktop(GetCurrentThreadId());
    if (desk)
        EnumDesktopWindows(desk, EnumLockWnd, (LPARAM)&lockWnd);
    if (lockWnd)
        SetForegroundWindow(lockWnd);

    int w = GetSystemMetrics(SM_CXSCREEN);
    int h = GetSystemMetrics(SM_CYSCREEN);
    if (w <= 0) w = 1920;
    if (h <= 0) h = 1080;
    int x = w / 2;

    if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return;
    int y = h - 30;
    SendAbsMouse(x, y, MOUSEEVENTF_LEFTDOWN);
    bool stopped = WaitForSingleObject(stop, 20) != WAIT_TIMEOUT;
    for (int i = 1; i <= 10 && !stopped; i++)
    {
        y = h - 30 - i * (h / 12);
        SendAbsMouse(x, y, 0);
        stopped = WaitForSingleObject(stop, 12) != WAIT_TIMEOUT;
    }
    SendAbsMouse(x, stopped ? y : 40, MOUSEEVENTF_LEFTUP);
    if (stopped || WaitForSingleObject(stop, 30) != WAIT_TIMEOUT) return;
    SendAbsMouse(x, h / 2, 0);
    SendAbsMouse(x, h / 2, MOUSEEVENTF_LEFTDOWN);
    SendAbsMouse(x, h / 2, MOUSEEVENTF_LEFTUP);

    ProvLog("DismissLockWallpaper");
}

static void PulseUnlock()
{
    HANDLE h = CreatePulseEvent();
    if (!h) return;
    SetEvent(h);
    CloseHandle(h);
}

static bool WriteTextFile(const wchar_t* path, const char* text,
    DWORD sharing = FILE_SHARE_READ | FILE_SHARE_WRITE)
{
    HANDLE h = CreateFileW(path, GENERIC_WRITE, sharing,
        nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD written = 0;
    DWORD size = (DWORD)strlen(text);
    bool ok = WriteFile(h, text, size, &written, nullptr) && written == size;
    CloseHandle(h);
    return ok;
}

static bool WriteClickHint(const char* hint)
{
    // Match the managed writer's exclusive write access to the pending hint.
    for (int attempt = 0; attempt < 3; ++attempt)
    {
        if (WriteTextFile(Paths().hint.c_str(), hint, FILE_SHARE_READ)) return true;
        if (GetLastError() != ERROR_SHARING_VIOLATION) return false;
        Sleep(10);
    }
    return false;
}

static void WriteResult(unsigned long long token, const char* status)
{
    if (!token) return;
    char text[64] = {};
    sprintf_s(text, "%llu|%s", token, status);
    WriteTextFile(Paths().result.c_str(), text);
    PulseUnlock();
}

static int HintCode()
{
    char raw[96] = {};
    if (!ReadUtf8File(Paths().hint.c_str(), raw, sizeof(raw))) return 0;
    if (strcmp(raw, "away") == 0) return 1;
    if (strcmp(raw, "fail") == 0) return 2;
    // Older pending hints do not have a start time and cannot outlive the old component.
    if (strcmp(raw, "waiting") == 0 || strcmp(raw, "timeout") == 0) return 4;
    constexpr char prefix[] = "waiting|";
    constexpr size_t prefixLength = sizeof(prefix) - 1;
    if (strncmp(raw, prefix, prefixLength) == 0)
    {
        ULONGLONG started = 0;
        auto end = strchr(raw + prefixLength, '|');
        if (!end) end = raw + strlen(raw);
        auto parsed = std::from_chars(raw + prefixLength, end, started);
        if (parsed.ec != std::errc() || parsed.ptr != end) return 0;
        const auto now = GetTickCount64();
        return started <= now && now - started < 25000 ? 3 : 4;
    }
    return 0;
}

static const wchar_t* HintText()
{
    switch (HintCode())
    {
    case 1: return L"设备不在附近，请确认蓝牙已开启后重试";
    case 2: return L"解锁失败，请检查密码与组件版本后重试";
    case 3: return L"正在确认设备";
    case 4: return L"等待超时，请确认后台监控已启动并更新锁屏组件";
    default: return nullptr;
    }
}

static bool WriteNowFile()
{
    // 只有物理控制台上的点击才向后台申请；不在远程锁屏触发本机蓝牙登录。
    if (CurrentSessionId() != WTSGetActiveConsoleSessionId()) return false;
    GUID click;
    wchar_t clickId[39] = {};
    if (FAILED(CoCreateGuid(&click)) || !StringFromGUID2(click, clickId, ARRAYSIZE(clickId)))
        return false;
    char line[96] = {};
    sprintf_s(line, "%llu|%ls", NowDotNetTicks(), clickId);
    char waiting[96] = {};
    sprintf_s(waiting, "waiting|%llu|%ls", GetTickCount64(), clickId);
    if (!WriteClickHint(waiting)) return false;
    if (!WriteTextFile(Paths().now.c_str(), line))
    {
        WriteClickHint("fail");
        return false;
    }
    PulseUnlock();
    return true;
}

static void WriteCancelFile()
{
    HANDLE h = CreateFileW(Paths().cancel.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return;
    char line[32] = {};
    int n = sprintf_s(line, "%llu", NowDotNetTicks());
    DWORD w = 0;
    if (n > 0) WriteFile(h, line, (DWORD)n, &w, nullptr);
    CloseHandle(h);
    DeleteFileW(Paths().warning.c_str());
}

static bool DpapiUnprotectFile(const wchar_t* path, wchar_t* domain, wchar_t* user, wchar_t* pass, DWORD cch)
{
    domain[0] = user[0] = 0;
    if (pass) pass[0] = 0;

    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz;
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart > 64 * 1024)
    {
        CloseHandle(h);
        return false;
    }
    DWORD n = (DWORD)sz.QuadPart;
    BYTE* blob = (BYTE*)LocalAlloc(LMEM_FIXED, n);
    if (!blob)
    {
        CloseHandle(h);
        return false;
    }
    DWORD read = 0;
    BOOL ok = ReadFile(h, blob, n, &read, nullptr);
    CloseHandle(h);
    if (!ok || read != n)
    {
        LocalFree(blob);
        return false;
    }

    DATA_BLOB in = {}, out = {};
    in.pbData = blob;
    in.cbData = read;
    if (!CryptUnprotectData(&in, nullptr, nullptr, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &out))
    {
        LocalFree(blob);
        ProvLog("CryptUnprotectData failed");
        return false;
    }
    LocalFree(blob);

    int wlen = MultiByteToWideChar(CP_UTF8, 0, (LPCSTR)out.pbData, (int)out.cbData, nullptr, 0);
    const auto wideSize = (wlen + 1) * sizeof(wchar_t);
    wchar_t* wide = wlen > 0 ? (wchar_t*)LocalAlloc(LMEM_FIXED, wideSize) : nullptr;
    bool decoded = wide && MultiByteToWideChar(
        CP_UTF8, 0, (LPCSTR)out.pbData, (int)out.cbData, wide, wlen) == wlen;
    SecureZeroMemory(out.pbData, out.cbData);
    LocalFree(out.pbData);
    if (!decoded)
    {
        if (wide)
        {
            SecureZeroMemory(wide, wideSize);
            LocalFree(wide);
        }
        return false;
    }
    wide[wlen] = 0;

    wchar_t* p1 = wcschr(wide, L'\n');
    wchar_t* p2 = p1 ? wcschr(p1 + 1, L'\n') : nullptr;
    bool valid = false;
    if (p2)
    {
        *p1 = 0;
        *p2 = 0;
        // Keep reading credentials saved with the legacy SID suffix.
        wchar_t* p3 = wcschr(p2 + 1, L'\n');
        if (p3) *p3 = 0;
        valid = p1[1] && p2[1] &&
            SUCCEEDED(StringCchCopyW(domain, cch, wide[0] ? wide : L".")) &&
            SUCCEEDED(StringCchCopyW(user, cch, p1 + 1)) &&
            (!pass || SUCCEEDED(StringCchCopyW(pass, cch, p2 + 1)));
    }

    SecureZeroMemory(wide, wideSize);
    LocalFree(wide);
    return valid;
}

static std::wstring QualifiedAccount(const wchar_t* domain, const wchar_t* user)
{
    wchar_t computer[MAX_COMPUTERNAME_LENGTH + 1] = {};
    DWORD size = ARRAYSIZE(computer);
    if (wcscmp(domain, L".") == 0 && GetComputerNameW(computer, &size))
        domain = computer;
    return std::wstring(domain) + L"\\" + user;
}

static std::wstring FindAccountSid(ICredentialProviderUserArray* users, DWORD count, const std::wstring& account)
{
    std::vector<std::wstring> listedSids;
    for (DWORD i = 0; i < count; ++i)
    {
        ICredentialProviderUser* user = nullptr;
        if (FAILED(users->GetAt(i, &user)) || !user) continue;
        PWSTR sid = nullptr;
        PWSTR name = nullptr;
        user->GetSid(&sid);
        user->GetStringValue(PKEY_Identity_QualifiedUserName, &name);
        if (sid && sid[0])
            listedSids.emplace_back(sid);
        bool matches = sid && sid[0] && name && _wcsicmp(name, account.c_str()) == 0;
        CoTaskMemFree(name);
        CoTaskMemFree(sid);
        user->Release();
        if (matches)
            return listedSids.back();
    }

    // A qualified login name can be an alias for the name in the user array.
    // Only use its resolved SID if that SID is offered by this LogonUI.
    BYTE accountSid[SECURITY_MAX_SID_SIZE] = {};
    DWORD sidSize = sizeof(accountSid);
    wchar_t domain[256] = {};
    DWORD domainSize = ARRAYSIZE(domain);
    SID_NAME_USE use;
    if (listedSids.empty() || !LookupAccountNameW(nullptr, account.c_str(), accountSid, &sidSize, domain, &domainSize, &use))
        return L"";
    PWSTR resolved = nullptr;
    if (!ConvertSidToStringSidW(accountSid, &resolved)) return L"";
    const auto match = std::find(listedSids.begin(), listedSids.end(), resolved);
    LocalFree(resolved);
    return match == listedSids.end() ? L"" : *match;
}

static void UnicodeStringInit(UNICODE_STRING* us, wchar_t* s)
{
    size_t len = 0;
    StringCchLengthW(s, 512, &len);
    us->Buffer = s;
    us->Length = (USHORT)(len * sizeof(wchar_t));
    us->MaximumLength = (USHORT)((len + 1) * sizeof(wchar_t));
}

static HRESULT PackUnlockLogon(const wchar_t* domain, const wchar_t* user, const wchar_t* pass,
    CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, BYTE** prgb, DWORD* pcb)
{
    KERB_INTERACTIVE_UNLOCK_LOGON kiul = {};
    kiul.Logon.MessageType = (cpus == CPUS_UNLOCK_WORKSTATION)
        ? KerbWorkstationUnlockLogon
        : KerbInteractiveLogon;

    wchar_t d[256], u[256], p[256];
    StringCchCopyW(d, 256, domain && domain[0] ? domain : L".");
    StringCchCopyW(u, 256, user);
    StringCchCopyW(p, 256, pass);
    UnicodeStringInit(&kiul.Logon.LogonDomainName, d);
    UnicodeStringInit(&kiul.Logon.UserName, u);
    UnicodeStringInit(&kiul.Logon.Password, p);

    const KERB_INTERACTIVE_LOGON* pkilIn = &kiul.Logon;
    DWORD cb = sizeof(kiul)
        + pkilIn->LogonDomainName.Length
        + pkilIn->UserName.Length
        + pkilIn->Password.Length;

    auto* out = (KERB_INTERACTIVE_UNLOCK_LOGON*)CoTaskMemAlloc(cb);
    if (!out) return E_OUTOFMEMORY;
    ZeroMemory(out, cb);
    out->Logon.MessageType = pkilIn->MessageType;
    ZeroMemory(&out->LogonId, sizeof(out->LogonId));

    BYTE* cursor = (BYTE*)out + sizeof(*out);

    auto append = [&](UNICODE_STRING* dest, const UNICODE_STRING* src)
    {
        dest->Length = src->Length;
        dest->MaximumLength = src->Length;
        dest->Buffer = (PWSTR)(cursor - (BYTE*)out);
        if (src->Length)
            CopyMemory(cursor, src->Buffer, src->Length);
        cursor += src->Length;
    };

    append(&out->Logon.LogonDomainName, &kiul.Logon.LogonDomainName);
    append(&out->Logon.UserName, &kiul.Logon.UserName);
    append(&out->Logon.Password, &kiul.Logon.Password);

    *prgb = (BYTE*)out;
    *pcb = cb;
    SecureZeroMemory(p, sizeof(p));
    return S_OK;
}

static HRESULT RetrieveNegotiateAuthPackage(ULONG* pul)
{
    HANDLE hLsa = nullptr;
    NTSTATUS n = LsaConnectUntrusted(&hLsa);
    if (n != 0) return HRESULT_FROM_NT(n);
    LSA_STRING name;
    name.Buffer = (PCHAR)"Negotiate";
    name.Length = 9;
    name.MaximumLength = 10;
    n = LsaLookupAuthenticationPackage(hLsa, &name, pul);
    LsaDeregisterLogonProcess(hLsa);
    return n == 0 ? S_OK : HRESULT_FROM_NT(n);
}

class UnlockCredential : public ICredentialProviderCredential2
{
public:
    UnlockCredential() : _ref(1), _cpus(CPUS_INVALID), _events(nullptr), _requestToken(0)
    {
        InterlockedIncrement(&g_dllRef);
    }
    ~UnlockCredential()
    {
        SafeRelease((IUnknown**)&_events);
        InterlockedDecrement(&g_dllRef);
    }

    HRESULT RuntimeClassInitialize(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus)
    {
        _cpus = cpus;
        return S_OK;
    }

    void SetAccount(const std::wstring& sid, const std::wstring& account, bool available)
    {
        _sid = sid;
        _account = account;
        _accountAvailable = available;
    }

    void RefreshWarnUi()
    {
        if (!_events) return;
        int remain = 0;
        bool warn = GetWarnRemain(&remain);
        wchar_t title[96] = {};
        if (warn)
            swprintf_s(title, L"即将解锁  %d 秒", remain);
        else
            StringCchCopyW(title, 96, L"蓝牙解锁");
        const wchar_t* hint = HintText();
        SetStatusText(title, hint ? hint :
            (warn ? L"点下面「取消本次解锁」可停止" : L"点「点击解锁」，设备在旁边即可解开"));
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv)
    {
        if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential ||
            riid == IID_ICredentialProviderCredential2)
        {
            *ppv = static_cast<ICredentialProviderCredential2*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        LONG c = InterlockedDecrement(&_ref);
        if (!c) delete this;
        return c;
    }

    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents* ev)
    {
        if (ev) ev->AddRef();
        SafeRelease((IUnknown**)&_events);
        _events = ev;
        return S_OK;
    }
    IFACEMETHODIMP UnAdvise()
    {
        SafeRelease((IUnknown**)&_events);
        return S_OK;
    }
    IFACEMETHODIMP SetSelected(BOOL* autoLogon)
    {
        *autoLogon = IsUnlockRequested() ? TRUE : FALSE;
        return S_OK;
    }
    IFACEMETHODIMP SetDeselected() { return S_OK; }
    IFACEMETHODIMP GetFieldState(DWORD fid, CREDENTIAL_PROVIDER_FIELD_STATE* pfs, CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pfis)
    {
        *pfis = CPFIS_NONE;
        int remain = 0;
        bool warn = GetWarnRemain(&remain);
        if (fid == FID_TILE || fid == FID_TITLE)
            *pfs = CPFS_DISPLAY_IN_BOTH;
        else if (fid == FID_CANCEL || fid == FID_UNLOCK_NOW)
            *pfs = CPFS_DISPLAY_IN_SELECTED_TILE;
        else
            *pfs = CPFS_DISPLAY_IN_SELECTED_TILE;
        return S_OK;
    }
    IFACEMETHODIMP GetStringValue(DWORD fid, LPWSTR* ppsz)
    {
        int remain = 0;
        bool warn = GetWarnRemain(&remain);
        wchar_t buf[96] = {};
        const wchar_t* text = L"";
        if (fid == FID_TITLE)
        {
            if (warn)
            {
                swprintf_s(buf, L"即将解锁  %d 秒", remain);
                text = buf;
            }
            else
                text = L"蓝牙解锁";
        }
        else if (fid == FID_SUBTITLE)
        {
            const wchar_t* hint = HintText();
            if (hint)
                text = hint;
            else
                text = warn ? L"点下面「取消本次解锁」可停止" : L"点「点击解锁」，设备在旁边即可解开";
        }
        else if (fid == FID_UNLOCK_NOW)
        {
            text = L"点击解锁";
        }
        else if (fid == FID_CANCEL)
        {
            text = L"取消本次解锁";
        }
        return SHStrDupW(text, ppsz);
    }
    IFACEMETHODIMP GetBitmapValue(DWORD fid, HBITMAP* phbmp)
    {
        if (!phbmp) return E_INVALIDARG;
        *phbmp = nullptr;
        if (fid != FID_TILE) return E_NOTIMPL;
        *phbmp = CreateTileBitmap();
        return *phbmp ? S_OK : E_OUTOFMEMORY;
    }
    IFACEMETHODIMP GetCheckboxValue(DWORD, BOOL*, LPWSTR*) { return E_NOTIMPL; }
    IFACEMETHODIMP GetSubmitButtonValue(DWORD, DWORD*) { return E_NOTIMPL; }
    IFACEMETHODIMP GetComboBoxValueCount(DWORD, DWORD*, DWORD*) { return E_NOTIMPL; }
    IFACEMETHODIMP GetComboBoxValueAt(DWORD, DWORD, LPWSTR*) { return E_NOTIMPL; }
    IFACEMETHODIMP SetStringValue(DWORD, LPCWSTR) { return E_NOTIMPL; }
    IFACEMETHODIMP SetCheckboxValue(DWORD, BOOL) { return E_NOTIMPL; }
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD, DWORD) { return E_NOTIMPL; }
    IFACEMETHODIMP CommandLinkClicked(DWORD fid)
    {
        if (fid == FID_UNLOCK_NOW)
        {
            bool requested = WriteNowFile();
            ProvLog(requested ? "user requested console click unlock" : "click unlock rejected: not console or write failed");
            if (requested) RefreshWarnUi();
            else SetStatusText(L"蓝牙解锁", L"请在本机锁屏上使用蓝牙解锁，并确认组件已正确安装");
            return S_OK;
        }
        if (fid != FID_CANCEL) return E_NOTIMPL;
        WriteCancelFile();
        ProvLog("user cancelled pending unlock");
        SetStatusText(L"已取消本次解锁", L"设备离开后再靠近才会再次解锁");
        return S_OK;
    }

    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr,
        CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs,
        LPWSTR* ppszOptionalStatusText,
        CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon)
    {
        *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
        *ppszOptionalStatusText = nullptr;
        *pcpsiOptionalStatusIcon = CPSI_NONE;
        ZeroMemory(pcpcs, sizeof(*pcpcs));

        // 没有后台验证过蓝牙的新鲜请求时，即使选中磁贴也不能提交凭据。
        unsigned long long token = 0;
        if (!_accountAvailable || !IsUnlockRequested(&token)) return S_OK;
        _requestToken = token;

        wchar_t domain[256] = {}, user[256] = {}, pass[256] = {};
        if (!DpapiUnprotectFile(Paths().credential.c_str(), domain, user, pass, ARRAYSIZE(domain)))
        {
            SecureZeroMemory(pass, sizeof(pass));
            WriteResult(token, "fail");
            DeleteFileW(Paths().request.c_str());
            ProvLog("GetSerialization: no saved credential");
            SHStrDupW(L"Windows password is not saved.", ppszOptionalStatusText);
            *pcpsiOptionalStatusIcon = CPSI_ERROR;
            return S_OK;
        }
        if (!_account.empty() && _wcsicmp(_account.c_str(), QualifiedAccount(domain, user).c_str()) != 0)
        {
            SecureZeroMemory(pass, sizeof(pass));
            WriteResult(token, "fail");
            DeleteFileW(Paths().request.c_str());
            ProvLog("GetSerialization: saved account changed");
            SHStrDupW(L"已配置的 Windows 账号已变更。请重新进入锁屏后重试。", ppszOptionalStatusText);
            *pcpsiOptionalStatusIcon = CPSI_ERROR;
            return S_OK;
        }

        BYTE* rgb = nullptr;
        DWORD cb = 0;
        HRESULT hr = PackUnlockLogon(domain, user, pass, _cpus, &rgb, &cb);
        SecureZeroMemory(pass, sizeof(pass));
        if (FAILED(hr))
        {
            WriteResult(token, "fail");
            DeleteFileW(Paths().request.c_str());
            ProvLog("GetSerialization: pack failed");
            return hr;
        }

        ULONG authPkg = 0;
        hr = RetrieveNegotiateAuthPackage(&authPkg);
        if (FAILED(hr))
        {
            CoTaskMemFree(rgb);
            WriteResult(token, "fail");
            DeleteFileW(Paths().request.c_str());
            ProvLog("GetSerialization: auth package failed");
            return hr;
        }

        pcpcs->ulAuthenticationPackage = authPkg;
        pcpcs->cbSerialization = cb;
        pcpcs->rgbSerialization = rgb;
        pcpcs->clsidCredentialProvider = CLSID_UnlockServerProvider;
        *pcpgsr = CPGSR_RETURN_CREDENTIAL_FINISHED;
        DeleteFileW(Paths().request.c_str());
        WriteResult(token, "submitted");
        ProvLog("GetSerialization: submitted");
        return S_OK;
    }

    IFACEMETHODIMP ReportResult(NTSTATUS status, NTSTATUS, LPWSTR* ppsz, CREDENTIAL_PROVIDER_STATUS_ICON* icon)
    {
        *ppsz = nullptr;
        *icon = CPSI_NONE;
        WriteResult(_requestToken, status == 0 ? "ok" : "fail");
        _requestToken = 0;
        if (status != 0)
        {
            SHStrDupW(L"Windows 拒绝登录，请检查保存的账号密码。", ppsz);
            *icon = CPSI_ERROR;
            ProvLog("ReportResult: logon failed");
        }
        else
            ProvLog("ReportResult: logon succeeded");
        return S_OK;
    }

    IFACEMETHODIMP GetUserSid(LPWSTR* sid)
    {
        if (_sid.empty())
        {
            *sid = nullptr;
            return S_FALSE;
        }
        return SHStrDupW(_sid.c_str(), sid);
    }

private:
    void SetStatusText(const wchar_t* title, const wchar_t* subtitle)
    {
        auto* events = _events;
        if (!events) return;
        events->AddRef();
        events->SetFieldString(this, FID_TITLE, title);
        if (_events == events)
            events->SetFieldString(this, FID_SUBTITLE, subtitle);
        events->Release();
    }

    LONG _ref;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus;
    ICredentialProviderCredentialEvents* _events;
    std::wstring _sid;
    std::wstring _account;
    bool _accountAvailable = true;
    unsigned long long _requestToken;
};

class UnlockProvider : public ICredentialProvider, public ICredentialProviderSetUserArray
{
public:
    UnlockProvider() : _ref(1), _cpus(CPUS_INVALID), _events(nullptr), _upAdvise(0), _cred(nullptr)
    {
        InterlockedIncrement(&g_dllRef);
    }
    ~UnlockProvider()
    {
        StopWatcher();
        if (_cred) _cred->Release();
        SafeRelease((IUnknown**)&_events);
        InterlockedDecrement(&g_dllRef);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv)
    {
        if (riid == IID_IUnknown || riid == IID_ICredentialProvider)
            *ppv = static_cast<ICredentialProvider*>(this);
        else if (riid == IID_ICredentialProviderSetUserArray)
            *ppv = static_cast<ICredentialProviderSetUserArray*>(this);
        else
        {
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        LONG c = InterlockedDecrement(&_ref);
        if (!c) delete this;
        return c;
    }

    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD)
    {
        if (cpus != CPUS_LOGON && cpus != CPUS_UNLOCK_WORKSTATION)
            return E_NOTIMPL;
        _cpus = cpus;
        if (_cred) { _cred->Release(); _cred = nullptr; }
        _cred = new (std::nothrow) UnlockCredential();
        if (!_cred) return E_OUTOFMEMORY;
        _cred->SetAccount(_userSid, _account, _accountAvailable);
        ProvLog(cpus == CPUS_UNLOCK_WORKSTATION ? "SetUsageScenario unlock" : "SetUsageScenario logon");
        return _cred->RuntimeClassInitialize(cpus);
    }
    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) { return E_NOTIMPL; }

    IFACEMETHODIMP Advise(ICredentialProviderEvents* ev, UINT_PTR up)
    {
        if (ev) ev->AddRef();
        UnAdvise();
        _events = ev;
        _upAdvise = up;
        if (!_events) return S_OK;
        HRESULT hr = StartWatcher();
        if (FAILED(hr))
        {
            UnAdvise();
            ProvLog("failed to start lock-screen monitoring");
        }
        return hr;
    }
    IFACEMETHODIMP UnAdvise()
    {
        StopWatcher();
        SafeRelease((IUnknown**)&_events);
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* pdw) { *pdw = FID_COUNT; return S_OK; }
    IFACEMETHODIMP GetFieldDescriptorAt(DWORD i, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd)
    {
        if (i >= FID_COUNT || !ppcpfd) return E_INVALIDARG;
        auto* fd = (CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*)CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR));
        if (!fd) return E_OUTOFMEMORY;
        ZeroMemory(fd, sizeof(*fd));
        fd->dwFieldID = i;
        if (i == FID_TILE)
        {
            fd->cpft = CPFT_TILE_IMAGE;
            fd->guidFieldType = CPFG_CREDENTIAL_PROVIDER_LOGO;
            SHStrDupW(L"Image", &fd->pszLabel);
        }
        else if (i == FID_TITLE)
        {
            fd->cpft = CPFT_LARGE_TEXT;
            fd->guidFieldType = CPFG_CREDENTIAL_PROVIDER_LABEL;
            SHStrDupW(L"蓝牙解锁", &fd->pszLabel);
        }
        else if (i == FID_UNLOCK_NOW)
        {
            fd->cpft = CPFT_COMMAND_LINK;
            SHStrDupW(L"点击解锁", &fd->pszLabel);
        }
        else if (i == FID_CANCEL)
        {
            fd->cpft = CPFT_COMMAND_LINK;
            SHStrDupW(L"取消本次解锁", &fd->pszLabel);
        }
        else
        {
            fd->cpft = CPFT_SMALL_TEXT;
            SHStrDupW(L"状态", &fd->pszLabel);
        }
        *ppcpfd = fd;
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault)
    {
        const bool available = _cred && _accountAvailable;
        *pdwCount = available ? 1 : 0;
        *pdwDefault = available ? 0 : CREDENTIAL_PROVIDER_NO_DEFAULT;
        BOOL autoLogon = available && IsUnlockRequested() ? TRUE : FALSE;
        *pbAutoLogonWithDefault = autoLogon;
        if (autoLogon) ProvLog("GetCredentialCount auto-logon");
        return S_OK;
    }
    IFACEMETHODIMP GetCredentialAt(DWORD i, ICredentialProviderCredential** ppcpc)
    {
        if (i != 0 || !_cred || !_accountAvailable) return E_INVALIDARG;
        return _cred->QueryInterface(IID_ICredentialProviderCredential, (void**)ppcpc);
    }

    IFACEMETHODIMP SetUserArray(ICredentialProviderUserArray* users)
    {
        _userSid.clear();
        _account.clear();
        _accountAvailable = !users;
        DWORD count = 0;
        if (users && SUCCEEDED(users->GetCount(&count)))
        {
            if (count == 0)
                _accountAvailable = true;
            else
            {
                wchar_t domain[256] = {}, username[256] = {};
                if (DpapiUnprotectFile(Paths().credential.c_str(), domain, username, nullptr, ARRAYSIZE(domain)))
                {
                    _account = QualifiedAccount(domain, username);
                    _userSid = FindAccountSid(users, count, _account);
                    _accountAvailable = !_userSid.empty();
                }
            }
        }
        if (_cred)
            _cred->SetAccount(_userSid, _account, _accountAvailable);
        return S_OK;
    }

private:
    enum : UINT { WatcherMessage = WM_APP + 1 };
    enum : LPARAM { RefreshFields = 1, Reenumerate = 2 };

    struct WatcherContext
    {
        HWND window;
        UINT_PTR generation;
        HANDLE stop = nullptr;
        HMODULE module = nullptr;

        ~WatcherContext()
        {
            if (stop) CloseHandle(stop);
        }

        bool IsStopping() const { return WaitForSingleObject(stop, 0) != WAIT_TIMEOUT; }

        void Post(LPARAM changes) const
        {
            if (!IsStopping())
                PostMessageW(window, WatcherMessage, generation, changes);
        }
    };

    static HRESULT LastWin32Failure()
    {
        const DWORD error = GetLastError();
        return HRESULT_FROM_WIN32(error ? error : ERROR_GEN_FAILURE);
    }

    HRESULT StartWatcher()
    {
        _watchWindow = CreateWindowExW(0, L"STATIC", nullptr, 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, nullptr, nullptr);
        if (!_watchWindow) return LastWin32Failure();
        if (!SetWindowSubclass(_watchWindow, WatcherWindowProc, 1, reinterpret_cast<DWORD_PTR>(this)))
            return E_FAIL;

        _stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!_stop) return LastWin32Failure();

        static LONG64 generation = 0;
        _watchGeneration = static_cast<UINT_PTR>(InterlockedIncrement64(&generation));
        auto state = std::unique_ptr<WatcherContext>(new (std::nothrow) WatcherContext{ _watchWindow, _watchGeneration });
        if (!state) return E_OUTOFMEMORY;
        auto process = GetCurrentProcess();
        if (!DuplicateHandle(process, _stop, process, &state->stop, 0, FALSE, DUPLICATE_SAME_ACCESS))
            return LastWin32Failure();

        // The worker owns its signal and module reference until it stops.
        if (g_hModule && !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            reinterpret_cast<LPCWSTR>(g_hModule), &state->module))
            return LastWin32Failure();

        auto* workerState = state.release();
        HANDLE thread = CreateThread(nullptr, 0, WatcherThread, workerState, 0, nullptr);
        if (!thread)
        {
            HRESULT hr = LastWin32Failure();
            if (workerState->module) FreeLibrary(workerState->module);
            delete workerState;
            return hr;
        }
        CloseHandle(thread);
        return S_OK;
    }

    void StopWatcher()
    {
        _watchGeneration = 0;
        auto window = _watchWindow;
        _watchWindow = nullptr;
        if (_stop)
        {
            SetEvent(_stop);
            CloseHandle(_stop);
            _stop = nullptr;
        }
        if (window)
        {
            RemoveWindowSubclass(window, WatcherWindowProc, 1);
            DestroyWindow(window);
        }
    }

    static LRESULT CALLBACK WatcherWindowProc(HWND window, UINT message, WPARAM generation, LPARAM changes,
        UINT_PTR, DWORD_PTR data)
    {
        if (message != WatcherMessage)
            return DefSubclassProc(window, message, generation, changes);

        auto* self = reinterpret_cast<UnlockProvider*>(data);
        if (self->_watchWindow != window || self->_watchGeneration != generation)
            return 0;

        // A Windows callback can re-enter UnAdvise or replace the credential.
        self->AddRef();
        if ((changes & Reenumerate) && self->_events)
        {
            auto* events = self->_events;
            events->AddRef();
            events->CredentialsChanged(self->_upAdvise);
            events->Release();
        }
        if ((changes & RefreshFields) && self->_watchWindow == window &&
            self->_watchGeneration == generation && self->_cred)
        {
            auto* credential = self->_cred;
            credential->AddRef();
            credential->RefreshWarnUi();
            credential->Release();
        }
        self->Release();
        return 0;
    }

    static DWORD WINAPI WatcherThread(LPVOID param)
    {
        std::unique_ptr<WatcherContext> state(static_cast<WatcherContext*>(param));
        HANDLE pulse = CreatePulseEvent();
        HANDLE waits[2] = { state->stop, pulse };
        bool warnActive = false;
        int lastRemain = -1;
        int lastHintCode = 0;
        unsigned long long lastAnimatedRequest = 0;
        while (true)
        {
            DWORD wait = WaitForMultipleObjects(pulse ? 2 : 1, waits, FALSE, 400);
            if (wait != WAIT_TIMEOUT && wait != WAIT_OBJECT_0 + 1)
            {
                if (wait == WAIT_FAILED) ProvLog("lock-screen monitor wait failed");
                break;
            }

            int remain = 0;
            bool warn = GetWarnRemain(&remain);
            bool warningStarted = warn && !warnActive;
            bool refresh = warn != warnActive || (warn && remain != lastRemain);
            warnActive = warn;
            lastRemain = remain;

            int hintCode = HintCode();
            refresh = refresh || hintCode != lastHintCode;
            lastHintCode = hintCode;
            if (refresh)
                state->Post(RefreshFields | (warningStarted ? Reenumerate : 0));

            if (warningStarted && !state->IsStopping())
            {
                DismissLockWallpaper(state->stop);
                ProvLog("pending unlock, show countdown");
            }

            unsigned long long request = 0;
            if (IsUnlockRequested(&request) && !state->IsStopping())
            {
                if (request != lastAnimatedRequest)
                {
                    lastAnimatedRequest = request;
                    DismissLockWallpaper(state->stop);
                }
                ProvLog("CredentialsChanged");
                state->Post(Reenumerate);
            }
        }
        if (pulse) CloseHandle(pulse);
        HMODULE module = state->module;
        state.reset();
        if (module) FreeLibraryAndExitThread(module, 0);
        return 0;
    }

    LONG _ref;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus;
    ICredentialProviderEvents* _events;
    UINT_PTR _upAdvise;
    UnlockCredential* _cred;
    HANDLE _stop = nullptr;
    HWND _watchWindow = nullptr;
    UINT_PTR _watchGeneration = 0;
    std::wstring _userSid;
    std::wstring _account;
    bool _accountAvailable = true;
};

class ClassFactory : public IClassFactory
{
public:
    ClassFactory() : _ref(1) { InterlockedIncrement(&g_dllRef); }
    ~ClassFactory() { InterlockedDecrement(&g_dllRef); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv)
    {
        if (riid == IID_IUnknown || riid == IID_IClassFactory)
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        LONG c = InterlockedDecrement(&_ref);
        if (!c) delete this;
        return c;
    }
    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv)
    {
        if (pUnkOuter) return CLASS_E_NOAGGREGATION;
        auto* p = new (std::nothrow) UnlockProvider();
        if (!p) return E_OUTOFMEMORY;
        HRESULT hr = p->QueryInterface(riid, ppv);
        p->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL f) { if (f) InterlockedIncrement(&g_dllRef); else InterlockedDecrement(&g_dllRef); return S_OK; }

private:
    LONG _ref;
};

BOOL APIENTRY DllMain(HMODULE h, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hModule = h;
        DisableThreadLibraryCalls(h);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow() { return g_dllRef > 0 ? S_FALSE : S_OK; }

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (rclsid != CLSID_UnlockServerProvider) return CLASS_E_CLASSNOTAVAILABLE;
    auto* f = new (std::nothrow) ClassFactory();
    if (!f) return E_OUTOFMEMORY;
    HRESULT hr = f->QueryInterface(riid, ppv);
    f->Release();
    return hr;
}

static HRESULT WriteReg(HKEY root, const wchar_t* sub, const wchar_t* name, const wchar_t* value)
{
    HKEY k = nullptr;
    LONG e = RegCreateKeyExW(root, sub, 0, nullptr, 0, KEY_WRITE, nullptr, &k, nullptr);
    if (e != ERROR_SUCCESS) return HRESULT_FROM_WIN32(e);
    e = RegSetValueExW(k, name, 0, REG_SZ, (const BYTE*)value, (DWORD)((wcslen(value) + 1) * sizeof(wchar_t)));
    RegCloseKey(k);
    return HRESULT_FROM_WIN32(e);
}

STDAPI DllRegisterServer()
{
    wchar_t path[MAX_PATH] = {};
    GetModuleFileNameW(g_hModule, path, MAX_PATH);
    HRESULT hr = WriteReg(HKEY_CLASSES_ROOT,
        L"CLSID\\{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}", nullptr, L"UnlockServer Credential Provider");
    if (SUCCEEDED(hr))
        hr = WriteReg(HKEY_CLASSES_ROOT,
            L"CLSID\\{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}\\InprocServer32", nullptr, path);
    if (SUCCEEDED(hr))
        hr = WriteReg(HKEY_CLASSES_ROOT,
            L"CLSID\\{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}\\InprocServer32", L"ThreadingModel", L"Apartment");
    if (SUCCEEDED(hr))
        hr = WriteReg(HKEY_LOCAL_MACHINE, kProviderKey, nullptr, L"UnlockServer");
    return hr;
}

STDAPI DllUnregisterServer()
{
    RegDeleteTreeW(HKEY_CLASSES_ROOT, L"CLSID\\{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}");
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, kProviderKey);
    return S_OK;
}
