// Devisafe Everywhere: Vendor Lock credential provider and filter (ADR-0022).
//
// Documented Windows interfaces only: ICredentialProvider, ICredentialProviderCredential, ICredentialProviderFilter.
// While HKLM\SOFTWARE\RentFoxxy\RDC\Lock\Restricted = 1 (and KillSwitch != 1) the filter hides the other providers for logon and
// unlock, and this provider shows one tile: vendor, reason, device reference, support contact and an unlock-code field. Codes go to
// the agent service over \\.\pipe\rdc-unlock (SYSTEM-only); the service checks them offline and keeps the back-off.
//
// Fail-safe rules (never leave a device with no working sign-in):
//   * Any error reading the lock state, or Restricted missing/0, or KillSwitch = 1: the filter allows every provider.
//   * The provider never stores, changes or reads user credentials or user files.
//   * If this DLL fails to load, Windows uses its normal providers; the agent notices the unlocked session, re-locks it and raises
//     lock_bypass_suspected.
// Built only in CI or with build.cmd; registered by the MSI only when the LOCKPROVIDER=1 property is set (off until VM-tested).

#include <windows.h>
#include <credentialprovider.h>
#include <new>
#include <string>
#include <strsafe.h>
#include <shlwapi.h>

#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shlwapi.lib")

// {6129C36C-0D34-4EA8-AD9F-76A570BB2F41}
static const CLSID CLSID_RdcProvider = {0x6129c36c, 0x0d34, 0x4ea8, {0xad, 0x9f, 0x76, 0xa5, 0x70, 0xbb, 0x2f, 0x41}};
// {C9EC79BC-1141-48B2-B472-AE4EA6098EE1}
static const CLSID CLSID_RdcFilter = {0xc9ec79bc, 0x1141, 0x48b2, {0xb4, 0x72, 0xae, 0x4e, 0xa6, 0x09, 0x8e, 0xe1}};

static const wchar_t kLockKey[] = L"SOFTWARE\\RentFoxxy\\RDC\\Lock";
static const wchar_t kPipe[] = L"\\\\.\\pipe\\rdc-unlock";

static LONG g_refs = 0;

// ---------------------------------------------------------------- lock state

struct LockView
{
    bool restricted = false;
    std::wstring vendor, deviceRef, support, instructions, reason;
};

static bool ReadDword(HKEY k, const wchar_t* name, DWORD& out)
{
    DWORD size = sizeof(out), type = 0;
    return RegQueryValueExW(k, name, nullptr, &type, reinterpret_cast<BYTE*>(&out), &size) == ERROR_SUCCESS && type == REG_DWORD;
}

// Minimal reader for the flat JSON object the agent writes ({"key":"value",...}; \" \\ \/ \n \uXXXX escapes).
static std::wstring JsonString(const std::wstring& json, const wchar_t* key)
{
    std::wstring needle = L"\"" + std::wstring(key) + L"\":\"";
    size_t at = json.find(needle);
    if (at == std::wstring::npos) return L"";
    std::wstring out;
    for (size_t i = at + needle.size(); i < json.size() && out.size() < 400; i++)
    {
        wchar_t c = json[i];
        if (c == L'"') break;
        if (c != L'\\' || i + 1 >= json.size()) { out += c; continue; }
        wchar_t e = json[++i];
        if (e == L'n') out += L' ';
        else if (e == L'u' && i + 4 < json.size())
        {
            wchar_t hex[5] = {json[i + 1], json[i + 2], json[i + 3], json[i + 4], 0};
            out += static_cast<wchar_t>(wcstoul(hex, nullptr, 16));
            i += 4;
        }
        else out += e;
    }
    return out;
}

// Fail-safe: anything unexpected means "not restricted".
static LockView ReadLock()
{
    LockView v;
    HKEY k = nullptr;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, kLockKey, 0, KEY_READ | KEY_WOW64_64KEY, &k) != ERROR_SUCCESS) return v;
    DWORD restricted = 0, kill = 0;
    bool ok = ReadDword(k, L"Restricted", restricted);
    ReadDword(k, L"KillSwitch", kill);
    wchar_t buf[4096] = {};
    DWORD size = sizeof(buf) - sizeof(wchar_t), type = 0;
    std::wstring display;
    if (RegQueryValueExW(k, L"Display", nullptr, &type, reinterpret_cast<BYTE*>(buf), &size) == ERROR_SUCCESS && type == REG_SZ) display = buf;
    RegCloseKey(k);
    v.restricted = ok && restricted == 1 && kill != 1;
    v.vendor = JsonString(display, L"vendor_name");
    v.deviceRef = JsonString(display, L"device_ref");
    v.support = JsonString(display, L"support_contact");
    v.instructions = JsonString(display, L"instructions");
    v.reason = JsonString(display, L"reason_category");
    if (v.vendor.empty()) v.vendor = L"your vendor";
    if (v.instructions.empty()) v.instructions = L"This laptop is restricted by its owner. Contact the vendor for an unlock code.";
    return v;
}

// Sends {"code":"..."} and reads {"ok":true|false,"message":"..."}. The service owns all checking and the back-off.
static bool AskService(const std::wstring& code, std::wstring& message)
{
    message = L"This laptop cannot check codes right now. Wait a minute and try again, or contact your vendor.";
    if (!WaitNamedPipeW(kPipe, 5000)) return false;
    HANDLE h = CreateFileW(kPipe, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    std::string req = "{\"code\":\"";
    for (wchar_t c : code) if (c >= L'0' && c <= L'9') req += static_cast<char>(c); // digits only: nothing else reaches the service
    req += "\"}\n";
    DWORD n = 0;
    bool ok = false;
    if (WriteFile(h, req.data(), static_cast<DWORD>(req.size()), &n, nullptr))
    {
        char resp[2048] = {};
        DWORD got = 0, total = 0;
        while (total < sizeof(resp) - 1 && ReadFile(h, resp + total, sizeof(resp) - 1 - total, &got, nullptr) && got > 0)
        {
            total += got;
            if (memchr(resp, '\n', total)) break;
        }
        int wlen = MultiByteToWideChar(CP_UTF8, 0, resp, static_cast<int>(total), nullptr, 0);
        std::wstring w(wlen, L'\0');
        MultiByteToWideChar(CP_UTF8, 0, resp, static_cast<int>(total), w.data(), wlen);
        ok = w.find(L"\"ok\":true") != std::wstring::npos;
        std::wstring m = JsonString(w, L"message");
        if (!m.empty()) message = m;
    }
    CloseHandle(h);
    return ok;
}

// ---------------------------------------------------------------- fields

enum Field { F_TITLE, F_REASON, F_CONTACT, F_CODE, F_SUBMIT, F_STATUS, F_COUNT };

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR kFields[F_COUNT] = {
    {F_TITLE, CPFT_LARGE_TEXT, const_cast<LPWSTR>(L"Restricted"), {0}},
    {F_REASON, CPFT_SMALL_TEXT, const_cast<LPWSTR>(L"Reason"), {0}},
    {F_CONTACT, CPFT_SMALL_TEXT, const_cast<LPWSTR>(L"Contact"), {0}},
    {F_CODE, CPFT_EDIT_TEXT, const_cast<LPWSTR>(L"Unlock code"), {0}},
    {F_SUBMIT, CPFT_SUBMIT_BUTTON, const_cast<LPWSTR>(L"Unlock"), {0}},
    {F_STATUS, CPFT_SMALL_TEXT, const_cast<LPWSTR>(L"Status"), {0}},
};

static HRESULT Dup(const std::wstring& s, PWSTR* out) { return SHStrDupW(s.c_str(), out); }

static HRESULT CopyDescriptor(DWORD i, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** out)
{
    auto* d = static_cast<CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*>(CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR)));
    if (!d) return E_OUTOFMEMORY;
    *d = kFields[i];
    HRESULT hr = SHStrDupW(kFields[i].pszLabel, &d->pszLabel);
    if (FAILED(hr)) { CoTaskMemFree(d); return hr; }
    *out = d;
    return S_OK;
}

// ---------------------------------------------------------------- credential (the tile)

class RdcCredential final : public ICredentialProviderCredential
{
    LONG _refs = 1;
    LockView _view;
    std::wstring _code, _status;
    ICredentialProviderCredentialEvents* _events = nullptr;

public:
    explicit RdcCredential(const LockView& v) : _view(v) { InterlockedIncrement(&g_refs); }
    ~RdcCredential() { if (_events) _events->Release(); InterlockedDecrement(&g_refs); }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    IFACEMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&_refs); if (!r) delete this; return r; }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential) { *ppv = static_cast<ICredentialProviderCredential*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents* e) override
    {
        if (_events) _events->Release();
        _events = e;
        if (_events) _events->AddRef();
        return S_OK;
    }
    IFACEMETHODIMP UnAdvise() override { if (_events) { _events->Release(); _events = nullptr; } return S_OK; }
    IFACEMETHODIMP SetSelected(BOOL* autoLogon) override { *autoLogon = FALSE; return S_OK; }
    IFACEMETHODIMP SetDeselected() override { SecureZeroMemory(_code.data(), _code.size() * sizeof(wchar_t)); _code.clear(); return S_OK; }

    IFACEMETHODIMP GetFieldState(DWORD i, CREDENTIAL_PROVIDER_FIELD_STATE* s, CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* is) override
    {
        if (i >= F_COUNT) return E_INVALIDARG;
        *s = CPFS_DISPLAY_IN_BOTH;
        *is = i == F_CODE ? CPFIS_FOCUSED : CPFIS_NONE;
        return S_OK;
    }

    IFACEMETHODIMP GetStringValue(DWORD i, PWSTR* out) override
    {
        switch (i)
        {
        case F_TITLE: return Dup(L"Restricted by " + _view.vendor, out);
        case F_REASON: return Dup(_view.instructions, out);
        case F_CONTACT:
            return Dup((_view.deviceRef.empty() ? L"" : L"Device " + _view.deviceRef + L".  ")
                       + (_view.support.empty() ? L"Contact your vendor." : L"Contact: " + _view.support), out);
        case F_CODE: return Dup(_code, out);
        case F_STATUS: return Dup(_status.empty() ? L"Enter the 11-digit code your vendor gives you." : _status, out);
        default: return E_INVALIDARG;
        }
    }

    IFACEMETHODIMP GetBitmapValue(DWORD, HBITMAP*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetCheckboxValue(DWORD, BOOL*, PWSTR*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetSubmitButtonValue(DWORD i, DWORD* adjacent) override
    {
        if (i != F_SUBMIT) return E_INVALIDARG;
        *adjacent = F_CODE;
        return S_OK;
    }
    IFACEMETHODIMP GetComboBoxValueCount(DWORD, DWORD*, DWORD*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetComboBoxValueAt(DWORD, DWORD, PWSTR*) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetStringValue(DWORD i, PCWSTR v) override
    {
        if (i != F_CODE) return E_INVALIDARG;
        _code = v ? std::wstring(v).substr(0, 40) : L"";
        return S_OK;
    }
    IFACEMETHODIMP SetCheckboxValue(DWORD, BOOL) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD, DWORD) override { return E_NOTIMPL; }
    IFACEMETHODIMP CommandLinkClicked(DWORD) override { return E_NOTIMPL; }

    // "Unlock" pressed: ask the service. This tile never produces a Windows credential; on success the restriction ends and the
    // normal sign-in options come back (LogonUI re-runs the filter when the user returns to the lock screen).
    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* resp, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*,
                                    PWSTR* statusText, CREDENTIAL_PROVIDER_STATUS_ICON* icon) override
    {
        std::wstring message;
        bool ok = AskService(_code, message);
        SecureZeroMemory(_code.data(), _code.size() * sizeof(wchar_t));
        _code.clear();
        if (ok) message += L" Press Esc, then sign in.";
        _status = message;
        if (_events)
        {
            _events->SetFieldString(this, F_STATUS, _status.c_str());
            _events->SetFieldString(this, F_CODE, L"");
        }
        *resp = CPGSR_NO_CREDENTIAL_FINISHED;
        *icon = ok ? CPSI_SUCCESS : CPSI_ERROR;
        return Dup(message, statusText);
    }

    IFACEMETHODIMP ReportResult(NTSTATUS, NTSTATUS, PWSTR* statusText, CREDENTIAL_PROVIDER_STATUS_ICON* icon) override
    {
        *statusText = nullptr;
        *icon = CPSI_NONE;
        return S_OK;
    }
};

// ---------------------------------------------------------------- provider

class RdcProvider final : public ICredentialProvider
{
    LONG _refs = 1;
    LockView _view;
    bool _active = false;

public:
    RdcProvider() { InterlockedIncrement(&g_refs); }
    ~RdcProvider() { InterlockedDecrement(&g_refs); }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    IFACEMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&_refs); if (!r) delete this; return r; }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_ICredentialProvider) { *ppv = static_cast<ICredentialProvider*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    // Only logon and unlock, and only while restricted. Otherwise E_NOTIMPL: Windows leaves this provider out entirely.
    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD) override
    {
        if (cpus != CPUS_LOGON && cpus != CPUS_UNLOCK_WORKSTATION) return E_NOTIMPL;
        _view = ReadLock();
        _active = _view.restricted;
        return _active ? S_OK : E_NOTIMPL;
    }
    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override { return E_NOTIMPL; }
    IFACEMETHODIMP Advise(ICredentialProviderEvents*, UINT_PTR) override { return S_OK; }
    IFACEMETHODIMP UnAdvise() override { return S_OK; }
    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* count) override { *count = F_COUNT; return S_OK; }
    IFACEMETHODIMP GetFieldDescriptorAt(DWORD i, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** out) override
    {
        if (i >= F_COUNT || !out) return E_INVALIDARG;
        return CopyDescriptor(i, out);
    }
    IFACEMETHODIMP GetCredentialCount(DWORD* count, DWORD* defaultIndex, BOOL* autoLogon) override
    {
        *count = _active ? 1 : 0;
        *defaultIndex = _active ? 0 : CREDENTIAL_PROVIDER_NO_DEFAULT;
        *autoLogon = FALSE;
        return S_OK;
    }
    IFACEMETHODIMP GetCredentialAt(DWORD i, ICredentialProviderCredential** out) override
    {
        if (!_active || i != 0 || !out) return E_INVALIDARG;
        *out = new (std::nothrow) RdcCredential(_view);
        return *out ? S_OK : E_OUTOFMEMORY;
    }
};

// ---------------------------------------------------------------- filter

class RdcFilter final : public ICredentialProviderFilter
{
    LONG _refs = 1;

public:
    RdcFilter() { InterlockedIncrement(&g_refs); }
    ~RdcFilter() { InterlockedDecrement(&g_refs); }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    IFACEMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&_refs); if (!r) delete this; return r; }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_ICredentialProviderFilter) { *ppv = static_cast<ICredentialProviderFilter*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP Filter(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD, GUID* providers, BOOL* allow, DWORD count) override
    {
        if (cpus != CPUS_LOGON && cpus != CPUS_UNLOCK_WORKSTATION) return S_OK;
        if (!ReadLock().restricted) return S_OK;
        // Hide the others only if our tile is actually in the list: never filter everything away.
        bool ours = false;
        for (DWORD i = 0; i < count; i++) if (IsEqualGUID(providers[i], CLSID_RdcProvider)) ours = true;
        if (!ours) return S_OK;
        for (DWORD i = 0; i < count; i++) allow[i] = IsEqualGUID(providers[i], CLSID_RdcProvider);
        return S_OK;
    }
    IFACEMETHODIMP UpdateRemoteCredential(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override
    {
        return E_NOTIMPL;
    }
};

// ---------------------------------------------------------------- COM plumbing

class Factory final : public IClassFactory
{
    LONG _refs = 1;
    bool _filter;

public:
    explicit Factory(bool filter) : _filter(filter) {}
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    IFACEMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&_refs); if (!r) delete this; return r; }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) { *ppv = static_cast<IClassFactory*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        IUnknown* obj = _filter ? static_cast<IUnknown*>(new (std::nothrow) RdcFilter()) : static_cast<IUnknown*>(new (std::nothrow) RdcProvider());
        if (!obj) return E_OUTOFMEMORY;
        HRESULT hr = obj->QueryInterface(riid, ppv);
        obj->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override { lock ? InterlockedIncrement(&g_refs) : InterlockedDecrement(&g_refs); return S_OK; }
};

extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    bool filter = IsEqualCLSID(clsid, CLSID_RdcFilter);
    if (!filter && !IsEqualCLSID(clsid, CLSID_RdcProvider)) return CLASS_E_CLASSNOTAVAILABLE;
    auto* f = new (std::nothrow) Factory(filter);
    if (!f) return E_OUTOFMEMORY;
    HRESULT hr = f->QueryInterface(riid, ppv);
    f->Release();
    return hr;
}

extern "C" HRESULT __stdcall DllCanUnloadNow() { return g_refs == 0 ? S_OK : S_FALSE; }

BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(h);
    return TRUE;
}
