// BackDesk SessionCore ordinary-RDP session holder.
// This is an independent minimal FreeRDP client used by the SessionCore service.
// It intentionally performs no input synthesis and no desktop UI rendering.

#include <freerdp/client.h>
#include <freerdp/constants.h>
#include <freerdp/error.h>
#include <freerdp/freerdp.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/settings.h>

#include <winpr/crt.h>
#include <winpr/synch.h>

#include <winsock2.h>

#include <algorithm>
#include <cctype>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <iostream>
#include <iterator>
#include <string>
#include <string_view>

namespace
{
struct SessionClientContext
{
    rdpClientContext client;
};

bool argument(int argc, char** argv, std::string_view name, std::string& output)
{
    for (int index = 1; index + 1 < argc; ++index)
    {
        if (name == argv[index])
        {
            output = argv[index + 1];
            return true;
        }
    }
    return false;
}

bool has_argument(int argc, char** argv, std::string_view name)
{
    for (int index = 1; index < argc; ++index)
        if (name == argv[index]) return true;
    return false;
}

unsigned long number(std::string_view text, unsigned long fallback)
{
    try
    {
        size_t used = 0;
        const auto value = std::stoul(std::string(text), &used, 10);
        return used == text.size() ? value : fallback;
    }
    catch (...) { return fallback; }
}

bool json_string(std::string_view json, std::string_view key, std::string& output)
{
    const std::string needle = "\"" + std::string(key) + "\"";
    const auto key_at = json.find(needle);
    if (key_at == std::string_view::npos) return false;
    auto at = json.find(':', key_at + needle.size());
    if (at == std::string_view::npos) return false;
    at = json.find('"', at + 1);
    if (at == std::string_view::npos) return false;
    std::string value;
    bool escaped = false;
    for (auto cursor = at + 1; cursor < json.size(); ++cursor)
    {
        const char current = json[cursor];
        if (escaped)
        {
            switch (current)
            {
                case 'n': value.push_back('\n'); break;
                case 'r': value.push_back('\r'); break;
                case 't': value.push_back('\t'); break;
                case 'b': value.push_back('\b'); break;
                case 'f': value.push_back('\f'); break;
                default: value.push_back(current); break;
            }
            escaped = false;
            continue;
        }
        if (current == '\\') { escaped = true; continue; }
        if (current == '"') { output = value; return true; }
        value.push_back(current);
    }
    return false;
}

bool diagnostics_enabled()
{
    const char* value = std::getenv("BACKDESK_SESSIONCORE_RDP_DIAGNOSTICS");
    return value != nullptr && std::string_view(value) == "1";
}

bool loopback_host(std::string host)
{
    std::transform(host.begin(), host.end(), host.begin(), [](unsigned char value) { return static_cast<char>(std::tolower(value)); });
    return host == "127.0.0.1" || host == "::1" || host == "localhost";
}

int verify_x509_certificate(freerdp*, const BYTE*, size_t, const char* host, UINT16, DWORD)
{
    const bool accept = host != nullptr && loopback_host(host);
    if (diagnostics_enabled()) std::cerr << "sessioncore x509 certificate callback accept=" << accept << '\n';
    return accept ? 2 : 0;
}

DWORD verify_certificate(freerdp*, const char* host, UINT16, const char*, const char*, const char*, const char*, DWORD)
{
    // Windows' loopback RDP endpoint uses a machine-generated certificate that is not
    // rooted in a public CA. Trust it only for this connection and only for loopback.
    // This is deliberately narrower than IgnoreCertificate.
    const bool accept = host != nullptr && loopback_host(host);
    return accept ? 2 : 0;
}

DWORD verify_changed_certificate(freerdp*, const char* host, UINT16, const char*, const char*, const char*,
                                 const char*, const char*, const char*, const char*, DWORD)
{
    const bool accept = host != nullptr && loopback_host(host);
    return accept ? 2 : 0;
}

void channel_connected(void* context, const ChannelConnectedEventArgs* args)
{
    freerdp_client_OnChannelConnectedEventHandler(context, args);
}

void channel_disconnected(void* context, const ChannelDisconnectedEventArgs* args)
{
    freerdp_client_OnChannelDisconnectedEventHandler(context, args);
}

BOOL pre_connect(freerdp* instance)
{
    if (!instance || !instance->context || !instance->context->settings || !instance->context->pubSub) return FALSE;
    auto* settings = instance->context->settings;
    if (!freerdp_settings_set_bool(settings, FreeRDP_CertificateCallbackPreferPEM, TRUE)) return FALSE;
    if (!freerdp_settings_set_uint32(settings, FreeRDP_OsMajorType, OSMAJORTYPE_WINDOWS)) return FALSE;
    if (!freerdp_settings_set_uint32(settings, FreeRDP_OsMinorType, OSMINORTYPE_WINDOWS_NT)) return FALSE;
    if (PubSub_SubscribeChannelConnected(instance->context->pubSub, channel_connected) < 0) return FALSE;
    if (PubSub_SubscribeChannelDisconnected(instance->context->pubSub, channel_disconnected) < 0) return FALSE;
    return TRUE;
}

BOOL begin_paint(rdpContext* context)
{
    if (!context || !context->gdi || !context->gdi->primary || !context->gdi->primary->hdc ||
        !context->gdi->primary->hdc->hwnd || !context->gdi->primary->hdc->hwnd->invalid)
        return TRUE;
    context->gdi->primary->hdc->hwnd->invalid->null = TRUE;
    return TRUE;
}

BOOL end_paint(rdpContext*)
{
    return TRUE;
}

BOOL post_connect(freerdp* instance)
{
    if (!instance || !instance->context || !instance->context->settings) return FALSE;
    if (!gdi_init(instance, PIXEL_FORMAT_XRGB32)) return FALSE;
    if (!freerdp_settings_set_bool(instance->context->settings, FreeRDP_DeactivateClientDecoding, TRUE)) return FALSE;
    instance->context->update->BeginPaint = begin_paint;
    instance->context->update->EndPaint = end_paint;
    return TRUE;
}

void post_disconnect(freerdp* instance)
{
    if (!instance || !instance->context) return;
    if (instance->context->pubSub)
    {
        PubSub_UnsubscribeChannelConnected(instance->context->pubSub, channel_connected);
        PubSub_UnsubscribeChannelDisconnected(instance->context->pubSub, channel_disconnected);
    }
    gdi_free(instance);
}

int logon_error_info(freerdp*, UINT32 data, UINT32 type)
{
    if (diagnostics_enabled())
        std::cerr << "sessioncore logon error data=" << freerdp_get_logon_error_info_data(data)
                  << " type=" << freerdp_get_logon_error_info_type(type)
                  << " rawData=0x" << std::hex << data << " rawType=0x" << type << std::dec << '\n';
    return 1;
}

BOOL authenticate_ex(freerdp*, char**, char**, char**, rdp_auth_reason reason)
{
    if (diagnostics_enabled()) std::cerr << "sessioncore authentication callback reason=" << static_cast<int>(reason) << '\n';
    return FALSE;
}

BOOL client_new(freerdp* instance, rdpContext*)
{
    if (!instance) return FALSE;
    instance->PreConnect = pre_connect;
    instance->PostConnect = post_connect;
    instance->PostDisconnect = post_disconnect;
    instance->VerifyX509Certificate = verify_x509_certificate;
    instance->LogonErrorInfo = logon_error_info;
    instance->AuthenticateEx = authenticate_ex;
    instance->VerifyCertificateEx = verify_certificate;
    instance->VerifyChangedCertificateEx = verify_changed_certificate;
    return TRUE;
}

void client_free(freerdp*, rdpContext*)
{
}

int client_start(rdpContext*)
{
    return 0;
}

int client_stop(rdpContext*)
{
    return 0;
}

BOOL client_global_init()
{
    return TRUE;
}

void client_global_uninit()
{
}

int client_entry_points(RDP_CLIENT_ENTRY_POINTS* points)
{
    ZeroMemory(points, sizeof(RDP_CLIENT_ENTRY_POINTS));
    points->Version = RDP_CLIENT_INTERFACE_VERSION;
    points->Size = sizeof(RDP_CLIENT_ENTRY_POINTS_V1);
    points->GlobalInit = client_global_init;
    points->GlobalUninit = client_global_uninit;
    points->ContextSize = sizeof(SessionClientContext);
    points->ClientNew = client_new;
    points->ClientFree = client_free;
    points->ClientStart = client_start;
    points->ClientStop = client_stop;
    return 0;
}

void secure_clear(std::string& value)
{
    if (!value.empty()) SecureZeroMemory(value.data(), value.size());
    value.clear();
}

class WinsockLifetime
{
  public:
    WinsockLifetime()
    {
        WSADATA data{};
        available = WSAStartup(MAKEWORD(2, 2), &data) == 0;
    }
    ~WinsockLifetime()
    {
        if (available) WSACleanup();
    }
    bool available;

  private:
    WinsockLifetime(const WinsockLifetime&) = delete;
    WinsockLifetime& operator=(const WinsockLifetime&) = delete;
};

int run(rdpContext* context)
{
    auto* instance = context->instance;
    DWORD result = 0;
    if (diagnostics_enabled()) std::cerr << "sessioncore connect begin\n";
    const bool connected = freerdp_connect(instance);
    if (diagnostics_enabled()) std::cerr << "sessioncore connect returned " << connected << '\n';
    if (!connected)
    {
        result = freerdp_get_last_error(context);
        std::cerr << "freerdp connect failed: 0x" << std::hex << result << '\n';
        freerdp_disconnect(instance);
        return result == 0 ? 1 : static_cast<int>(result & 0xff);
    }

    std::cout << "connected\n";
    std::cout.flush();
    HANDLE handles[MAXIMUM_WAIT_OBJECTS]{};
    while (!freerdp_shall_disconnect_context(context))
    {
        const DWORD count = freerdp_get_event_handles(context, handles, ARRAYSIZE(handles));
        if (count == 0)
        {
            std::cerr << "freerdp event handles unavailable\n";
            break;
        }
        const DWORD status = WaitForMultipleObjects(count, handles, FALSE, INFINITE);
        if (status == WAIT_FAILED)
        {
            std::cerr << "freerdp wait failed: " << GetLastError() << '\n';
            break;
        }
        if (!freerdp_check_event_handles(context))
        {
            result = freerdp_get_last_error(context);
            if (result != FREERDP_ERROR_SUCCESS) std::cerr << "freerdp event error: 0x" << std::hex << result << '\n';
            break;
        }
    }

    freerdp_disconnect(instance);
    return result == FREERDP_ERROR_SUCCESS || result == 0 ? 0 : static_cast<int>(result & 0xff);
}
}

int main(int argc, char** argv)
{
    if (argc == 2 && std::string_view(argv[1]) == "--describe")
    {
        std::cout << "backdesk-rdp-session transport=freerdp ordinaryRdp=true headless=true credentials=stdin certificate=loopback-session-only captureInput=external\n";
        return 0;
    }

    WinsockLifetime winsock;
    if (!winsock.available)
    {
        std::cerr << "could not initialize Winsock\n";
        return 1;
    }

    std::string server, port_text, client_name, width_text, height_text, keyboard_layout_text;
    if (!argument(argc, argv, "--server", server) || !argument(argc, argv, "--port", port_text) ||
        !argument(argc, argv, "--client-name", client_name) || !argument(argc, argv, "--width", width_text) ||
        !argument(argc, argv, "--height", height_text))
    {
        std::cerr << "usage: backdesk-rdp-session --server <loopback> --port <port> --client-name <name> --width <px> --height <px> [--keyboard-layout <id>] [--require-independent-account]\n";
        return 2;
    }
    argument(argc, argv, "--keyboard-layout", keyboard_layout_text);
    // The managed service performs the strict account/session ownership checks before and
    // after connection. The argument is accepted so callers can make that requirement explicit.
    (void)has_argument(argc, argv, "--require-independent-account");

    const auto port = number(port_text, 0);
    const auto width = number(width_text, 0);
    const auto height = number(height_text, 0);
    const auto keyboard_layout = keyboard_layout_text.empty() ? 0 : number(keyboard_layout_text, 0);
    if (!loopback_host(server) || port == 0 || port > 65535 || width == 0 || height == 0 || width > UINT16_MAX ||
        height > UINT16_MAX || client_name.empty())
    {
        std::cerr << "invalid loopback RDP connection arguments\n";
        return 2;
    }

    std::string input((std::istreambuf_iterator<char>(std::cin)), std::istreambuf_iterator<char>());
    if (input.empty() || input.size() > 65536)
    {
        std::cerr << "credential JSON missing or too large\n";
        return 2;
    }
    std::string username, password, domain;
    if (!json_string(input, "username", username) || !json_string(input, "password", password))
    {
        secure_clear(input);
        std::cerr << "credential JSON needs username and password strings\n";
        return 2;
    }
    if (const auto slash = username.find('\\'); slash != std::string::npos)
    {
        domain = username.substr(0, slash);
        username.erase(0, slash + 1);
    }
    if (domain == ".") domain.clear();

    RDP_CLIENT_ENTRY_POINTS entry_points{};
    client_entry_points(&entry_points);
    auto* context = freerdp_client_context_new(&entry_points);
    if (!context || !context->instance || !context->settings)
    {
        secure_clear(input);
        secure_clear(password);
        std::cerr << "could not allocate FreeRDP client context\n";
        return 1;
    }

    int exit_code = 1;
    auto* settings = context->settings;
    bool configured =
        freerdp_settings_set_string(settings, FreeRDP_ServerHostname, server.c_str()) &&
        freerdp_settings_set_uint32(settings, FreeRDP_ServerPort, static_cast<UINT32>(port)) &&
        freerdp_settings_set_string(settings, FreeRDP_Username, username.c_str()) &&
        freerdp_settings_set_string(settings, FreeRDP_Password, password.c_str()) &&
        freerdp_settings_set_string(settings, FreeRDP_Domain, domain.empty() ? nullptr : domain.c_str()) &&
        freerdp_settings_set_string(settings, FreeRDP_ClientHostname, client_name.c_str()) &&
        freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, static_cast<UINT32>(width)) &&
        freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, static_cast<UINT32>(height));
    if (configured && keyboard_layout != 0)
        configured = freerdp_settings_set_uint32(settings, FreeRDP_KeyboardLayout, static_cast<UINT32>(keyboard_layout));
    if (!configured)
    {
        std::cerr << "could not configure FreeRDP connection\n";
    }
    else
    {
        secure_clear(input);
        secure_clear(password);
        if (freerdp_client_start(context) != 0)
        {
            std::cerr << "could not start FreeRDP client\n";
        }
        else
        {
            exit_code = run(context);
        }
        if (freerdp_client_stop(context) != 0 && exit_code == 0) exit_code = 1;
    }

    secure_clear(input);
    secure_clear(password);
    freerdp_client_context_free(context);
    return exit_code;
}
