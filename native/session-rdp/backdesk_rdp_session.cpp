// BackDesk SessionCore ordinary-RDP session holder.
// This is an independent minimal FreeRDP client used by the SessionCore service.
// It keeps the service-owned session lease and brokers desktop frames plus user input to the local BackDesk viewer.

#include <freerdp/client.h>
#include <freerdp/constants.h>
#include <freerdp/error.h>
#include <freerdp/freerdp.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/settings.h>
#include <freerdp/input.h>
#include <freerdp/update.h>

#include <winpr/crt.h>
#include <winpr/synch.h>

#include <winsock2.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <iostream>
#include <iterator>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace
{
void append_le16(std::vector<uint8_t>& output, uint16_t value)
{
    output.push_back(static_cast<uint8_t>(value & 0xff));
    output.push_back(static_cast<uint8_t>((value >> 8) & 0xff));
}

void append_le32(std::vector<uint8_t>& output, uint32_t value)
{
    output.push_back(static_cast<uint8_t>(value & 0xff));
    output.push_back(static_cast<uint8_t>((value >> 8) & 0xff));
    output.push_back(static_cast<uint8_t>((value >> 16) & 0xff));
    output.push_back(static_cast<uint8_t>((value >> 24) & 0xff));
}

void append_le64(std::vector<uint8_t>& output, uint64_t value)
{
    append_le32(output, static_cast<uint32_t>(value & 0xffffffffu));
    append_le32(output, static_cast<uint32_t>(value >> 32));
}

uint32_t read_le32(const uint8_t* value)
{
    return static_cast<uint32_t>(value[0]) |
        (static_cast<uint32_t>(value[1]) << 8) |
        (static_cast<uint32_t>(value[2]) << 16) |
        (static_cast<uint32_t>(value[3]) << 24);
}

bool send_all(SOCKET socket, const uint8_t* data, size_t length)
{
    while (length != 0)
    {
        const int sent = send(socket, reinterpret_cast<const char*>(data), static_cast<int>(std::min<size_t>(length, 65536)), 0);
        if (sent <= 0) return false;
        data += sent;
        length -= static_cast<size_t>(sent);
    }
    return true;
}

class ViewerBroker
{
  public:
    ViewerBroker() = default;
    ViewerBroker(const ViewerBroker&) = delete;
    ViewerBroker& operator=(const ViewerBroker&) = delete;
    ~ViewerBroker() { Stop(); }

    bool Start(uint32_t port, std::string key, rdpContext* context)
    {
        if (port == 0 || port > 65535 || key.size() < 16 || context == nullptr) return false;
        Stop();
        stopping = false;
        this->key = std::move(key);
        this->context = context;
        listenPort = static_cast<uint16_t>(port);
        worker = std::thread([this] { Run(); });
        return true;
    }

    void Stop()
    {
        stopping = true;
        const SOCKET listener = listenSocket.exchange(INVALID_SOCKET);
        if (listener != INVALID_SOCKET) closesocket(listener);
        const SOCKET client = clientSocket.load();
        if (client != INVALID_SOCKET) shutdown(client, SD_BOTH);
        if (worker.joinable()) worker.join();
    }

  private:
    std::atomic<bool> stopping{false};
    std::atomic<SOCKET> listenSocket{INVALID_SOCKET};
    std::atomic<SOCKET> clientSocket{INVALID_SOCKET};
    std::thread worker;
    std::string key;
    rdpContext* context = nullptr;
    uint16_t listenPort = 0;

    void Run()
    {
        SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        if (listener == INVALID_SOCKET) return;
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        address.sin_port = htons(listenPort);
        if (bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof(address)) != 0 || listen(listener, 1) != 0)
        {
            closesocket(listener);
            return;
        }
        listenSocket.store(listener);
        while (!stopping)
        {
            fd_set readable;
            FD_ZERO(&readable);
            FD_SET(listener, &readable);
            timeval delay{};
            delay.tv_usec = 200000;
            const int ready = select(0, &readable, nullptr, nullptr, &delay);
            if (stopping) break;
            if (ready <= 0 || !FD_ISSET(listener, &readable)) continue;
            SOCKET client = accept(listener, nullptr, nullptr);
            if (client == INVALID_SOCKET) continue;
            HandleClient(client);
        }
    }

    bool WaitReadable(SOCKET socket, uint32_t milliseconds)
    {
        fd_set readable;
        FD_ZERO(&readable);
        FD_SET(socket, &readable);
        timeval delay{};
        delay.tv_sec = static_cast<long>(milliseconds / 1000);
        delay.tv_usec = static_cast<long>((milliseconds % 1000) * 1000);
        return select(0, &readable, nullptr, nullptr, &delay) > 0 && FD_ISSET(socket, &readable);
    }

    bool Handshake(SOCKET socket)
    {
        std::string line;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!stopping && std::chrono::steady_clock::now() < deadline && line.size() < 256)
        {
            if (!WaitReadable(socket, 250)) continue;
            char buffer[128];
            const int received = recv(socket, buffer, sizeof(buffer), 0);
            if (received <= 0) return false;
            line.append(buffer, buffer + received);
            if (line.find('\n') != std::string::npos) break;
        }
        const auto newline = line.find('\n');
        if (newline == std::string::npos) return false;
        std::string offered = line.substr(0, newline);
        while (!offered.empty() && (offered.back() == '\r' || offered.back() == ' ')) offered.pop_back();
        if (offered != "BDVIEW1 " + key) return false;
        static constexpr char ok[] = "BDOK1\n";
        return send_all(socket, reinterpret_cast<const uint8_t*>(ok), sizeof(ok) - 1);
    }

    void HandleClient(SOCKET client)
    {
        int noDelay = 1;
        setsockopt(client, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&noDelay), sizeof(noDelay));
        clientSocket.store(client);
        std::vector<uint8_t> previousFrame;
        uint32_t previousWidth = 0, previousHeight = 0, previousStride = 0;
        uint64_t frameId = 0;
        bool authenticated = Handshake(client);
        std::atomic<bool> inputOpen{authenticated};
        std::thread inputWorker;
        if (authenticated) inputWorker = std::thread([this, client, &inputOpen] { ReadInput(client, inputOpen); });
        auto nextFrame = std::chrono::steady_clock::now();
        while (authenticated && !stopping && inputOpen.load())
        {
            const auto now = std::chrono::steady_clock::now();
            if (now < nextFrame)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(5));
                continue;
            }
            if (!SendFrame(client, previousFrame, previousWidth, previousHeight, previousStride, frameId)) break;
            nextFrame = now + std::chrono::milliseconds(33);
        }
        inputOpen.store(false);
        shutdown(client, SD_BOTH);
        if (inputWorker.joinable()) inputWorker.join();
        if (clientSocket.exchange(INVALID_SOCKET) == client)
        {
            closesocket(client);
        }
    }

    static bool MouseInput(const uint8_t* message)
    {
        return read_le32(message + 4) == 1;
    }

    static bool MoveOnlyInput(const uint8_t* message)
    {
        constexpr uint32_t moveFlag = 0x0800;
        return MouseInput(message) && read_le32(message + 8) == moveFlag;
    }

    void ReadInput(SOCKET client, std::atomic<bool>& inputOpen)
    {
        std::vector<uint8_t> pendingInput;
        while (!stopping)
        {
            uint8_t input[4096];
            const int received = recv(client, reinterpret_cast<char*>(input), sizeof(input), 0);
            if (received <= 0) break;
            pendingInput.insert(pendingInput.end(), input, input + received);
            size_t processed = 0;
            bool valid = true;
            while (valid && processed + 24 <= pendingInput.size())
            {
                const uint8_t* message = pendingInput.data() + processed;
                if (MoveOnlyInput(message) && processed + 48 <= pendingInput.size() && MouseInput(message + 24))
                {
                    processed += 24;
                    continue;
                }
                valid = ProcessInput(message);
                processed += 24;
            }
            if (processed != 0) pendingInput.erase(pendingInput.begin(), pendingInput.begin() + static_cast<std::ptrdiff_t>(processed));
            if (!valid) break;
        }
        inputOpen.store(false);
        shutdown(client, SD_BOTH);
    }

    bool ProcessInput(const uint8_t* message)
    {
        if (message[0] != 'B' || message[1] != 'D' || message[2] != 'I' || message[3] != 'N') return false;
        const uint32_t type = read_le32(message + 4);
        const uint32_t p1 = read_le32(message + 8);
        const uint32_t p2 = read_le32(message + 12);
        const uint32_t p3 = read_le32(message + 16);
        if (context == nullptr || context->input == nullptr) return true;
        switch (type)
        {
            case 1:
                return freerdp_input_send_mouse_event(context->input, static_cast<uint16_t>(p1), static_cast<uint16_t>(p2), static_cast<uint16_t>(p3)) != FALSE;
            case 2:
                return freerdp_input_send_keyboard_event(context->input, static_cast<uint16_t>(p1), static_cast<uint8_t>(p2)) != FALSE;
            case 3:
                return freerdp_input_send_unicode_keyboard_event(context->input, static_cast<uint16_t>(p1), static_cast<uint16_t>(p2)) != FALSE;
            case 4:
                return freerdp_input_send_focus_in_event(context->input, static_cast<uint16_t>(p1)) != FALSE;
            default:
                return true;
        }
    }

    bool SendFrame(SOCKET client, std::vector<uint8_t>& previousFrame, uint32_t& previousWidth, uint32_t& previousHeight,
                   uint32_t& previousStride, uint64_t& frameId)
    {
        if (context == nullptr || context->update == nullptr || context->gdi == nullptr) return true;
        std::vector<uint8_t> frame;
        uint32_t width = 0, height = 0, stride = 0;
        rdp_update_lock(context->update);
        rdpGdi* gdi = context->gdi;
        if (gdi->primary_buffer != nullptr && gdi->width > 0 && gdi->height > 0 && gdi->stride != 0)
        {
            width = static_cast<uint32_t>(gdi->width);
            height = static_cast<uint32_t>(gdi->height);
            stride = gdi->stride;
            const uint64_t size64 = static_cast<uint64_t>(stride) * height;
            if (stride >= width * 4 && size64 <= 128ull * 1024ull * 1024ull)
            {
                frame.resize(static_cast<size_t>(size64));
                memcpy(frame.data(), gdi->primary_buffer, frame.size());
            }
        }
        rdp_update_unlock(context->update);
        if (frame.empty()) return true;

        const bool fullFrame = previousFrame.size() != frame.size() || previousWidth != width || previousHeight != height ||
                               previousStride != stride;
        if (fullFrame)
        {
            std::vector<uint8_t> header;
            header.reserve(32);
            header.push_back('B'); header.push_back('D'); header.push_back('F'); header.push_back('R');
            append_le32(header, 1);
            append_le32(header, width);
            append_le32(header, height);
            append_le32(header, stride);
            append_le32(header, static_cast<uint32_t>(frame.size()));
            append_le64(header, ++frameId);
            if (!send_all(client, header.data(), header.size())) return false;
            if (!send_all(client, frame.data(), frame.size())) return false;
        }
        else
        {
            constexpr uint32_t tileSize = 64;
            uint64_t dirtyFrameId = 0;
            std::vector<uint8_t> tilePayload;
            for (uint32_t y = 0; y < height; y += tileSize)
            {
                const uint32_t tileHeight = std::min(tileSize, height - y);
                for (uint32_t x = 0; x < width; x += tileSize)
                {
                    const uint32_t tileWidth = std::min(tileSize, width - x);
                    const size_t rowBytes = static_cast<size_t>(tileWidth) * 4;
                    bool dirty = false;
                    for (uint32_t row = 0; row < tileHeight && !dirty; row++)
                    {
                        const size_t offset = static_cast<size_t>(y + row) * stride + static_cast<size_t>(x) * 4;
                        dirty = memcmp(frame.data() + offset, previousFrame.data() + offset, rowBytes) != 0;
                    }
                    if (!dirty) continue;
                    if (dirtyFrameId == 0) dirtyFrameId = ++frameId;
                    tilePayload.assign(rowBytes * tileHeight, 0);
                    for (uint32_t row = 0; row < tileHeight; row++)
                    {
                        const size_t sourceOffset = static_cast<size_t>(y + row) * stride + static_cast<size_t>(x) * 4;
                        memcpy(tilePayload.data() + static_cast<size_t>(row) * rowBytes, frame.data() + sourceOffset, rowBytes);
                    }
                    std::vector<uint8_t> header;
                    header.reserve(48);
                    header.push_back('B'); header.push_back('D'); header.push_back('F'); header.push_back('R');
                    append_le32(header, 2);
                    append_le32(header, width);
                    append_le32(header, height);
                    append_le32(header, x);
                    append_le32(header, y);
                    append_le32(header, tileWidth);
                    append_le32(header, tileHeight);
                    append_le32(header, static_cast<uint32_t>(rowBytes));
                    append_le32(header, static_cast<uint32_t>(tilePayload.size()));
                    append_le64(header, dirtyFrameId);
                    if (!send_all(client, header.data(), header.size())) return false;
                    if (!send_all(client, tilePayload.data(), tilePayload.size())) return false;
                }
            }
        }
        previousFrame = std::move(frame);
        previousWidth = width;
        previousHeight = height;
        previousStride = stride;
        return true;
    }
};

struct SessionClientContext
{
    rdpClientContext client;
    ViewerBroker* viewer = nullptr;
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
    if (!gdi_init(instance, PIXEL_FORMAT_BGRX32)) return FALSE;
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

BOOL client_new(freerdp* instance, rdpContext* context)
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
    if (context != nullptr && reinterpret_cast<SessionClientContext*>(context)->viewer == nullptr)
        reinterpret_cast<SessionClientContext*>(context)->viewer = new ViewerBroker();
    return TRUE;
}

void client_free(freerdp*, rdpContext* context)
{
    auto* session = reinterpret_cast<SessionClientContext*>(context);
    if (session != nullptr && session->viewer != nullptr)
    {
        session->viewer->Stop();
        delete session->viewer;
        session->viewer = nullptr;
    }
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

uint32_t viewer_port = 0;
std::string viewer_key;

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
    auto* session = reinterpret_cast<SessionClientContext*>(context);
    if (session != nullptr && session->viewer != nullptr && viewer_port != 0 && !viewer_key.empty())
    {
        if (!session->viewer->Start(viewer_port, viewer_key, context)) std::cerr << "sessioncore viewer broker failed to start\n";
        else std::cerr << "sessioncore viewer broker listening port=" << viewer_port << "\n";
    }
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

    if (session != nullptr && session->viewer != nullptr) session->viewer->Stop();
    freerdp_disconnect(instance);
    return result == FREERDP_ERROR_SUCCESS || result == 0 ? 0 : static_cast<int>(result & 0xff);
}
}

int main(int argc, char** argv)
{
    if (argc == 2 && std::string_view(argv[1]) == "--describe")
    {
        std::cout << "backdesk-rdp-session transport=freerdp ordinaryRdp=true headless=false credentials=stdin certificate=loopback-session-only captureInput=embedded-broker\n";
        return 0;
    }

    WinsockLifetime winsock;
    if (!winsock.available)
    {
        std::cerr << "could not initialize Winsock\n";
        return 1;
    }

    std::string server, port_text, client_name, width_text, height_text, keyboard_layout_text, viewer_port_text;
    if (!argument(argc, argv, "--server", server) || !argument(argc, argv, "--port", port_text) ||
        !argument(argc, argv, "--client-name", client_name) || !argument(argc, argv, "--width", width_text) ||
        !argument(argc, argv, "--height", height_text))
    {
        std::cerr << "usage: backdesk-rdp-session --server <loopback> --port <port> --client-name <name> --width <px> --height <px> [--keyboard-layout <id>] [--require-independent-account]\n";
        return 2;
    }
    argument(argc, argv, "--keyboard-layout", keyboard_layout_text);
    argument(argc, argv, "--viewer-port", viewer_port_text);
    argument(argc, argv, "--viewer-key", viewer_key);
    // The managed service performs the strict account/session ownership checks before and
    // after connection. The argument is accepted so callers can make that requirement explicit.
    (void)has_argument(argc, argv, "--require-independent-account");

    const auto port = number(port_text, 0);
    const auto width = number(width_text, 0);
    const auto height = number(height_text, 0);
    const auto keyboard_layout = keyboard_layout_text.empty() ? 0 : number(keyboard_layout_text, 0);
    viewer_port = viewer_port_text.empty() ? 0 : number(viewer_port_text, 0);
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
    std::string stdin_viewer_key;
    if (json_string(input, "viewerKey", stdin_viewer_key) && viewer_key.empty()) viewer_key = stdin_viewer_key;
    secure_clear(stdin_viewer_key);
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
