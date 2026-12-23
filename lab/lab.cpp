// lab.cpp - the online check of TinySteamClient: a host that drives steamclient64.dll the way an
// engine does, and a probe that asks it over UDP the way a server browser does.
//
//   tinysteam_lab run [options]       loads the library next to itself, or the one --dll names, logs
//                                     a game server on to Steam and checks what comes back
//         --interface 2..16             the game server version the engine was built against
//         --client 6..23                the SteamClient version it asks for first
//   tinysteam_lab probe <ip> <port>   asks the server browser queries of a server running the shim
//   tinysteam_lab steamapi --sdk <dll> [options]
//                                     puts Valve's own steam_api.dll or steam_api64.dll between: it loads
//                                     the library as it does for an engine, and everything goes through it
//
// The offline checks (Core.Tests) need nothing but the .NET SDK and prove the layouts and the rules;
// this one proves them against the real Steam and over a real socket. run connects to Steam, and
// with advertising on it puts the server on Steam's list for half a minute, under the app id it is
// given and under a name that says what it is; --no-advertise keeps it off the list.
//
// The library is loaded, never linked: the host asks for what an engine asks for (SteamClient, and
// SteamGameServer through it), reads its callbacks through the exports the SDK's shim reads them
// by, and hands it the datagrams of a UDP socket bound to the game port. The probe's datagrams go
// from the machine's own address to that socket, which is not loopback as far as the library is
// concerned, so the challenge handshake is asked for as it would be of a stranger.
//
// A run starts without a cached list of CMs (TINYSTEAM_CMLIST names a file of its own, removed
// first), so that the library finds the CMs the way it does on a machine it has never run on:
// from the Web API, or from the eight it carries built in while that does not answer. --cache
// keeps the file of the run before.
//
// steamapi puts the SDK's own shim between host and library. Valve's steam_api.dll of Steamworks
// SDK 1.34 (the one in Half-Life's folder, which asks for the interfaces of that SDK beside the
// game server before it lets one start) or a steam_api64.dll of 1.58 on (the generation of the
// Sven Co-op engine, which hands out flat functions) is named with --sdk; it loads the library the
// way it does for an engine, from the working directory first and then from the directory of this
// program, and what an engine does is done through its code: the init, the callbacks it dispatches
// into the objects registered with it, and - of the later generation - the flat functions it
// jumps into the vtable with. The library it loaded is compared with the one this program loads
// itself; if it is another, nothing further is asked of it.
//
// Which library the SDK's shim loads is its own search. The generation of 1.58 on loads a local one
// first; the one of 1.34 loads the client the registry names while Steam runs
// (HKCU\Software\Valve\Steam\ActiveProcess\SteamClientDll) before it looks for a
// steamclient.dll of its own - and names nothing on a server machine. --steam-not-running hides
// the user's registry from this process for the init, as it is where Steam does not run.

#include "layouts.h"
#include "steamworks.h"

#include <algorithm>
#include <array>
#include <bit>
#include <charconv>
#include <chrono>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <set>
#include <sstream>
#include <string>
#include <thread>
#include <type_traits>
#include <utility>
#include <vector>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#else
#include <arpa/inet.h>
#include <dlfcn.h>
#include <netinet/in.h>
#include <poll.h>
#include <sys/socket.h>
#include <sys/types.h>
#include <unistd.h>
#endif

namespace {

// ---------------------------------------------------------------------------------------
// Reporting
// ---------------------------------------------------------------------------------------

const std::chrono::steady_clock::time_point g_start = std::chrono::steady_clock::now();
int g_passed;
int g_failed;
int g_skipped;

double seconds()
{
    return std::chrono::duration<double>(std::chrono::steady_clock::now() - g_start).count();
}

// NOLINTBEGIN(cert-dcl50-cpp,modernize-avoid-variadic-functions,cppcoreguidelines-init-variables)
// The one place that takes printf's arguments: every report goes through it.
void line(const char* format, ...)
{
    std::printf("[%6.1fs] ", seconds());
    va_list arguments;
    va_start(arguments, format);
    std::vprintf(format, arguments);
    va_end(arguments);
    std::printf("\n");
    (void)std::fflush(stdout);
}
// NOLINTEND(cert-dcl50-cpp,modernize-avoid-variadic-functions,cppcoreguidelines-init-variables)

void check(bool ok, const std::string& what, const std::string& detail = std::string())
{
    if (ok)
    {
        g_passed++;
        line("PASS %s", what.c_str());
    }
    else
    {
        g_failed++;
        line("FAIL %s%s%s", what.c_str(), detail.empty() ? "" : ": ", detail.c_str());
    }
}

void skip(const std::string& what, const std::string& why)
{
    g_skipped++;
    line("SKIP %s: %s", what.c_str(), why.c_str());
}

// A check that prints only when it fails: what one client version hands out is dozens of checks,
// and what is wanted of them is the count and anything that failed.
bool quiet(bool ok, const std::string& what, const std::string& detail = std::string())
{
    if (ok)
        g_passed++;
    else
    {
        g_failed++;
        line("FAIL %s%s%s", what.c_str(), detail.empty() ? "" : ": ", detail.c_str());
    }
    return ok;
}

std::string join(const std::vector<std::string>& parts)
{
    std::string text;
    for (const std::string& part : parts)
        text += (text.empty() ? "" : "; ") + part;
    return text;
}

// A version number as the interface names carry it: 006, 015.
std::string threeDigits(int number)
{
    char digits[4];
    (void)std::snprintf(digits, sizeof digits, "%03d", number);
    return digits;
}

int summary()
{
    line("%d passed, %d failed, %d skipped", g_passed, g_failed, g_skipped);
    return g_failed == 0 ? 0 : 1;
}

// ---------------------------------------------------------------------------------------
// Addresses, as the engine hands them to Steam: a.b.c.d is (a << 24) | (b << 16) | (c << 8) | d.
// ---------------------------------------------------------------------------------------

constexpr uint32_t addressOf(uint8_t a, uint8_t b, uint8_t c, uint8_t d)
{
    return (static_cast<uint32_t>(a) << 24) | (static_cast<uint32_t>(b) << 16) | (static_cast<uint32_t>(c) << 8) | static_cast<uint32_t>(d);
}

constexpr uint32_t kLoopback = addressOf(127, 0, 0, 1);

std::string describe(uint32_t address)
{
    char text[16];
    (void)std::snprintf(text, sizeof text, "%u.%u.%u.%u", address >> 24, (address >> 16) & 0xFF, (address >> 8) & 0xFF, address & 0xFF);
    return text;
}

// An address as text, a.b.c.d: four numbers up to 255, and nothing else.
bool parseAddress(const std::string& text, uint32_t& address)
{
    const char* at = text.data();
    const char* const end = at + text.size();
    std::array<uint8_t, 4> parts = {};
    for (size_t i = 0; i < parts.size(); i++)
    {
        unsigned value = 0;
        const auto [last, failure] = std::from_chars(at, end, value);
        if (failure != std::errc() || last == at || value > 255)
            return false;
        parts[i] = static_cast<uint8_t>(value);
        at = last;
        if (i + 1 < parts.size())
        {
            if (at == end || *at != '.')
                return false;
            at++;
        }
    }
    address = addressOf(parts[0], parts[1], parts[2], parts[3]);
    return at == end;
}

sockaddr_in socketAddress(uint32_t address, uint16_t port)
{
    sockaddr_in result = {};
    result.sin_family = AF_INET;
    result.sin_port = htons(port);
    result.sin_addr.s_addr = htonl(address);
    return result;
}

// ---------------------------------------------------------------------------------------
// A UDP socket
// ---------------------------------------------------------------------------------------

class UdpSocket
{
public:
    UdpSocket() = default;
    UdpSocket(const UdpSocket&) = delete;
    UdpSocket& operator=(const UdpSocket&) = delete;
    UdpSocket(UdpSocket&&) = delete;
    UdpSocket& operator=(UdpSocket&&) = delete;
    ~UdpSocket() { close(); }

#ifdef _WIN32
    using Native = SOCKET;
    static constexpr Native kInvalid = INVALID_SOCKET;
#else
    using Native = int;
    static constexpr Native kInvalid = -1;
#endif

    // Binds to one address (0: all of them) and a port (0: whichever is free).
    bool bind(uint32_t address, uint16_t port, std::string& error)
    {
#ifdef _WIN32
        if (!s_started)
        {
            WSADATA data;
            if (WSAStartup(MAKEWORD(2, 2), &data) != 0)
            {
                error = "WSAStartup failed";
                return false;
            }
            s_started = true;
        }
#endif
        m_socket = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (m_socket == kInvalid)
        {
            error = "no UDP socket";
            return false;
        }

        sockaddr_in local = socketAddress(address, port);
        if (::bind(m_socket, reinterpret_cast<sockaddr*>(&local), sizeof local) != 0)
        {
            error = "the UDP port " + std::to_string(port) + " is taken";
            close();
            return false;
        }

        return true;
    }

    [[nodiscard]] bool sendTo(uint32_t address, uint16_t port, const std::vector<uint8_t>& datagram) const
    {
        sockaddr_in peer = socketAddress(address, port);
        const auto sent = ::sendto(m_socket, reinterpret_cast<const char*>(datagram.data()), static_cast<int>(datagram.size()), 0,
            reinterpret_cast<sockaddr*>(&peer), sizeof peer);
        return sent > 0 && static_cast<size_t>(sent) == datagram.size();
    }

    // One datagram, if one arrives within the time: its length, or 0 when none did.
    int receive(uint8_t* buffer, int capacity, uint32_t& fromAddress, uint16_t& fromPort, int timeoutMilliseconds) const
    {
#ifdef _WIN32
        fd_set readers;
        FD_ZERO(&readers);
        FD_SET(m_socket, &readers);
        timeval timeout = {};
        timeout.tv_sec = timeoutMilliseconds / 1000;
        timeout.tv_usec = static_cast<decltype(timeout.tv_usec)>(timeoutMilliseconds % 1000) * 1000;
        if (::select(0, &readers, nullptr, nullptr, &timeout) <= 0)
            return 0;
#else
        pollfd reader = {};
        reader.fd = m_socket;
        reader.events = POLLIN;
        if (::poll(&reader, 1, timeoutMilliseconds) <= 0 || (reader.revents & POLLIN) == 0)
            return 0;
#endif

        sockaddr_in peer = {};
        socklen_t length = sizeof peer;
        const auto received = ::recvfrom(m_socket, reinterpret_cast<char*>(buffer), capacity, 0, reinterpret_cast<sockaddr*>(&peer), &length);
        if (received <= 0)
            return 0;

        fromAddress = ntohl(peer.sin_addr.s_addr);
        fromPort = ntohs(peer.sin_port);
        // At most the capacity came in, so the length is an int.
        return static_cast<int>(received);
    }

    [[nodiscard]] Native handle() const { return m_socket; }

    void close()
    {
        if (m_socket == kInvalid)
            return;
#ifdef _WIN32
        ::closesocket(m_socket);
#else
        ::close(m_socket);
#endif
        m_socket = kInvalid;
    }

private:
#ifdef _WIN32
    static bool s_started;
#endif
    Native m_socket = kInvalid;
};

#ifdef _WIN32
bool UdpSocket::s_started = false;
#endif

// The address a datagram to the internet would leave by. Connecting a UDP socket chooses it and
// sends nothing; loopback where there is no way out.
uint32_t primaryAddress()
{
    UdpSocket socket;
    std::string error;
    if (!socket.bind(0, 0, error))
        return kLoopback;

    sockaddr_in elsewhere = socketAddress(addressOf(8, 8, 8, 8), 53);
    if (::connect(socket.handle(), reinterpret_cast<sockaddr*>(&elsewhere), sizeof elsewhere) != 0)
        return kLoopback;

    sockaddr_in local = {};
    socklen_t length = sizeof local;
    if (::getsockname(socket.handle(), reinterpret_cast<sockaddr*>(&local), &length) != 0)
        return kLoopback;
    return ntohl(local.sin_addr.s_addr);
}

// ---------------------------------------------------------------------------------------
// The library
// ---------------------------------------------------------------------------------------

using CreateInterfaceFn = void* (*)(const char*, int*);
using BGetCallbackFn = int (*)(HSteamPipe, CallbackMsg_t*);
using FreeLastCallbackFn = int (*)(HSteamPipe);

class Library
{
public:
    Library() = default;
    Library(const Library&) = delete;
    Library& operator=(const Library&) = delete;
    Library(Library&&) = delete;
    Library& operator=(Library&&) = delete;
    ~Library() = default;

    // The library pins itself in the process - the .NET runtime in it cannot be unloaded - so
    // there is nothing to undo at the end of a run.
    bool open(const std::string& path, std::string& error)
    {
#ifdef _WIN32
        const int wideLength = MultiByteToWideChar(CP_ACP, 0, path.c_str(), -1, nullptr, 0);
        std::wstring wide(static_cast<size_t>(wideLength > 0 ? wideLength : 0), L'\0');
        if (wideLength > 0)
            MultiByteToWideChar(CP_ACP, 0, path.c_str(), -1, wide.data(), wideLength);
        wide.resize(wideLength > 1 ? static_cast<size_t>(wideLength - 1) : 0);
        m_module = !wide.empty() ? LoadLibraryW(wide.c_str()) : nullptr;
        if (m_module == nullptr)
            error = "LoadLibrary failed, Windows error " + std::to_string(GetLastError());
#else
        m_module = dlopen(path.c_str(), RTLD_NOW | RTLD_LOCAL);
        if (m_module == nullptr)
            error = dlerror();
#endif
        return m_module != nullptr;
    }

    void* symbol(const char* name) const
    {
#ifdef _WIN32
        // A procedure address is a function pointer; an object pointer is what is asked for.
        static_assert(sizeof(FARPROC) == sizeof(void*), "FARPROC and void* must have the same size");
        FARPROC procedure = GetProcAddress(m_module, name);
        void* address = nullptr;
        if (procedure != nullptr)
            std::memcpy(&address, &procedure, sizeof address);
        return address;
#else
        return dlsym(m_module, name);
#endif
    }

private:
#ifdef _WIN32
    HMODULE m_module = nullptr;
#else
    void* m_module = nullptr;
#endif
};

// ---------------------------------------------------------------------------------------
// Server browser queries
// ---------------------------------------------------------------------------------------

constexpr uint8_t kInfo = 'T';
constexpr uint8_t kPlayers = 'U';
constexpr uint8_t kRules = 'V';
constexpr uint32_t kNoChallenge = 0xFFFFFFFF;

std::vector<uint8_t> littleEndian(uint32_t value)
{
    return {static_cast<uint8_t>(value), static_cast<uint8_t>(value >> 8), static_cast<uint8_t>(value >> 16), static_cast<uint8_t>(value >> 24)};
}

// An A2S_INFO: the connectionless header, the type, the key with its NUL, then the tail.
std::vector<uint8_t> infoRequest(const char* key, const std::vector<uint8_t>& tail = {})
{
    std::vector<uint8_t> datagram = {0xFF, 0xFF, 0xFF, 0xFF, kInfo};
    datagram.insert(datagram.end(), key, key + std::strlen(key) + 1);
    datagram.insert(datagram.end(), tail.begin(), tail.end());
    return datagram;
}

// A2S_PLAYER or A2S_RULES: the header, the type, then the tail.
std::vector<uint8_t> request(uint8_t type, const std::vector<uint8_t>& tail = {})
{
    std::vector<uint8_t> datagram = {0xFF, 0xFF, 0xFF, 0xFF, type};
    datagram.insert(datagram.end(), tail.begin(), tail.end());
    return datagram;
}

bool isReply(const std::vector<uint8_t>& datagram)
{
    return datagram.size() >= 5 && datagram[0] == 0xFF && datagram[1] == 0xFF && datagram[2] == 0xFF && datagram[3] == 0xFF;
}

uint8_t typeOf(const std::vector<uint8_t>& datagram)
{
    return isReply(datagram) ? datagram[4] : 0;
}

std::string describeType(uint8_t type)
{
    return type == 0 ? std::string("nothing") : "'" + std::string(1, static_cast<char>(type)) + "'";
}

std::string describe(const std::vector<std::vector<uint8_t>>& replies)
{
    if (replies.empty())
        return "nothing came back";

    std::string text;
    for (const std::vector<uint8_t>& reply : replies)
        text += (text.empty() ? "" : ", ") + describeType(typeOf(reply)) + " of " + std::to_string(reply.size()) + " bytes";
    return text;
}

// Walks a reply; what is not there to read leaves it failed.
struct Reader
{
    Reader(const std::vector<uint8_t>& datagram, size_t at)
        : data(datagram.data()), length(datagram.size()), at(at)
    {
    }

    uint8_t byte()
    {
        if (at >= length)
        {
            ok = false;
            return 0;
        }
        return data[at++];
    }

    uint16_t uint16()
    {
        const uint16_t low = byte();
        const uint16_t high = byte();
        return static_cast<uint16_t>(low | (high << 8));
    }

    uint32_t uint32()
    {
        uint32_t value = 0;
        for (int i = 0; i < 4; i++)
            value |= static_cast<uint32_t>(byte()) << (8 * i);
        return value;
    }

    uint64_t uint64()
    {
        uint64_t value = 0;
        for (int i = 0; i < 8; i++)
            value |= static_cast<uint64_t>(byte()) << (8 * i);
        return value;
    }

    float single()
    {
        uint32_t bits = uint32();
        float value = 0.0F;
        std::memcpy(&value, &bits, sizeof value);
        return value;
    }

    std::string text()
    {
        std::string value;
        while (at < length && data[at] != 0)
            value.push_back(static_cast<char>(data[at++]));
        if (at >= length)
            ok = false;
        else
            at++;
        return value;
    }

    // Whole and nothing failing: a reply that ends in the middle of a field, or that carries bytes
    // past its last one, does not read back.
    [[nodiscard]] bool done() const
    {
        return ok && at == length;
    }

    const uint8_t* data;
    size_t length;
    size_t at;
    bool ok = true;
};

struct Info
{
    uint8_t protocol = 0;
    std::string name;
    std::string map;
    std::string folder;
    std::string game;
    uint16_t appId = 0;
    uint8_t players = 0;
    uint8_t maxPlayers = 0;
    uint8_t bots = 0;
    char serverType = 0;
    char operatingSystem = 0;
    bool password = false;
    bool secure = false;
    std::string version;
    uint8_t flags = 0;
    uint16_t gamePort = 0;
    uint64_t steamId = 0;
    uint16_t spectatorPort = 0;
    std::string spectatorName;
    std::string tags;
    uint64_t gameId = 0;
};

// S2A_INFO Source: the fields in the order they are laid out, the extra-data flags last, and what
// they name behind them.
bool readInfo(const std::vector<uint8_t>& reply, Info& info)
{
    Reader reader(reply, 5);
    info.protocol = reader.byte();
    info.name = reader.text();
    info.map = reader.text();
    info.folder = reader.text();
    info.game = reader.text();
    info.appId = reader.uint16();
    info.players = reader.byte();
    info.maxPlayers = reader.byte();
    info.bots = reader.byte();
    info.serverType = static_cast<char>(reader.byte());
    info.operatingSystem = static_cast<char>(reader.byte());
    info.password = reader.byte() != 0;
    info.secure = reader.byte() != 0;
    info.version = reader.text();
    if (reader.at < reader.length)
        info.flags = reader.byte();
    if (info.flags & 0x80)
        info.gamePort = reader.uint16();
    if (info.flags & 0x10)
        info.steamId = reader.uint64();
    if (info.flags & 0x40)
    {
        info.spectatorPort = reader.uint16();
        info.spectatorName = reader.text();
    }
    if (info.flags & 0x20)
        info.tags = reader.text();
    if (info.flags & 0x01)
        info.gameId = reader.uint64();
    return reader.done();
}

struct Player
{
    std::string name;
    int32_t score = 0;
    float duration = 0;
    uint8_t index = 0;
};

bool readPlayers(const std::vector<uint8_t>& reply, std::vector<Player>& players)
{
    Reader reader(reply, 5);
    const uint8_t count = reader.byte();
    for (size_t i = 0; i < count && reader.ok; i++)
    {
        Player player;
        player.index = reader.byte();
        player.name = reader.text();
        player.score = static_cast<int32_t>(reader.uint32());
        player.duration = reader.single();
        players.push_back(player);
    }
    return reader.done();
}

using Rules = std::vector<std::pair<std::string, std::string>>;

// S2A_RULES: the count of all the rules up front, then name and value to the end of the packet.
bool readRules(const std::vector<uint8_t>& reply, uint16_t& count, Rules& rules)
{
    Reader reader(reply, 5);
    count = reader.uint16();
    while (reader.at < reader.length && reader.ok)
    {
        const std::string name = reader.text();
        const std::string value = reader.text();
        if (reader.ok)
            rules.emplace_back(name, value);
    }
    return reader.done();
}

// What the host told the library, for the replies to be held against. The probe alone knows none
// of it, and holds them to the protocol only.
struct Expected
{
    uint32_t appId = 0;
    uint16_t gamePort = 0;
    uint64_t steamId = 0;
    std::string name;
    std::string map;
    std::string folder;
    std::string game;
    std::string tags;
    int maxPlayers = 0;
    int players = 0;
    int bots = 0;
};

// The game ID of an app id, as the real client makes it where 64 bits are asked for.
uint64_t gameIdOf(uint32_t appId)
{
    return (static_cast<uint64_t>(appId & 0xFF000000) << 2) | (appId & 0xFFFFFF);
}

// ---------------------------------------------------------------------------------------
// The probe: what a server browser asks, and what the real client's answers are
// ---------------------------------------------------------------------------------------

using WhileWaiting = std::function<void()>;

class Probe
{
public:
    Probe(const UdpSocket& socket, uint32_t address, uint16_t port, WhileWaiting whileWaiting)
        : m_socket(socket), m_address(address), m_port(port), m_whileWaiting(std::move(whileWaiting))
    {
    }

    // Sends and gathers what comes back: until the line is quiet after the first reply, or
    // nothing came for a while. Nothing at all where nothing is the answer.
    const std::vector<std::vector<uint8_t>>& send(const std::vector<uint8_t>& datagram)
    {
        m_replies.clear();
        if (!m_socket.sendTo(m_address, m_port, datagram))
            return m_replies;

        auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(1500);
        auto quiet = deadline;
        for (;;)
        {
            if (std::chrono::steady_clock::now() >= (m_replies.empty() ? deadline : quiet))
                break;

            uint8_t buffer[4096];
            uint32_t fromAddress = 0;
            uint16_t fromPort = 0;
            const int received = m_socket.receive(buffer, sizeof buffer, fromAddress, fromPort, 10);
            if (received > 0 && fromAddress == m_address && fromPort == m_port)
            {
                m_replies.emplace_back(buffer, buffer + received);
                quiet = std::chrono::steady_clock::now() + std::chrono::milliseconds(300);
            }
            else if (received <= 0)
            {
                m_whileWaiting();
            }
        }
        return m_replies;
    }

    // A request that carries the challenge. The secret behind it changes every few seconds; a
    // request that ran into a change is repeated once with the challenge it was handed instead.
    const std::vector<std::vector<uint8_t>>& ask(const std::vector<uint8_t>& datagram)
    {
        const uint32_t before = m_challenge;
        const std::vector<std::vector<uint8_t>>& replies = send(datagram);
        uint32_t handed = 0;
        if (before != kNoChallenge && challengeOf(replies, handed) && handed != before)
        {
            m_challenge = handed;
            return send(replace(datagram, littleEndian(before), littleEndian(handed)));
        }
        return replies;
    }

    // The whole of what a server browser does with a server, as the real client answers it.
    void sequence(const Expected* expected)
    {
        // A2S_INFO without a challenge is answered with S2A_CHALLENGE, nine bytes, and with nothing else.
        uint32_t handed = 0;
        const std::vector<std::vector<uint8_t>>& bare = send(infoRequest("Source Engine Query"));
        check(challengeOf(bare, handed), "A2S_INFO without a challenge is answered with S2A_CHALLENGE, nine bytes", describe(bare));
        if (!challengeOf(bare, handed))
            return;

        m_challenge = handed;
        check(m_challenge != kNoChallenge, "the challenge handed out is never the protocol's own 'none'");
        const char* holds = expected != nullptr ? "the info reply says what the engine said" : "the info reply holds against the protocol";

        // The first request by the book carries 0xFFFFFFFF, which is no challenge either.
        const std::vector<std::vector<uint8_t>>& wildcard = send(infoRequest("Source Engine Query", littleEndian(kNoChallenge)));
        check(wildcard.size() == 1 && typeOf(wildcard[0]) == 'A', "A2S_INFO with 0xFFFFFFFF is answered with S2A_CHALLENGE", describe(wildcard));

        // With the challenge: the reply, carrying the server's identities.
        Info info;
        if (infoReply("A2S_INFO with the challenge is answered with S2A_INFO", info))
            hold(info, true, expected, holds);

        // The key is matched without regard to case.
        const std::vector<std::vector<uint8_t>>& insensitive = ask(infoRequest("source engine query", littleEndian(m_challenge)));
        check(insensitive.size() == 1 && typeOf(insensitive[0]) == 'I', "the key of an A2S_INFO is matched without regard to case", describe(insensitive));

        // What may follow the challenge: a word whose low bit says that a revision follows. A
        // request that names one is not told the SteamID and the game ID again.
        std::vector<uint8_t> revision = littleEndian(m_challenge);
        revision.insert(revision.end(), {1, 0, 0, 0, 7, 0, 0, 0});
        if (infoReplyOf(send(infoRequest("Source Engine Query", revision)), "a request that names a revision is answered with S2A_INFO", info))
            hold(info, false, expected, "a request that names a revision gets neither SteamID nor game ID");

        std::vector<uint8_t> word = littleEndian(m_challenge);
        word.insert(word.end(), {2, 0, 0, 0});
        if (infoReplyOf(send(infoRequest("Source Engine Query", word)), "a request with the word alone is answered with S2A_INFO", info))
            hold(info, true, expected, holds);

        players(expected);
        rules(expected);
        silence();
    }

    // One A2S_INFO with the challenge, read apart.
    bool infoReply(const std::string& what, Info& info)
    {
        return infoReplyOf(ask(infoRequest("Source Engine Query", littleEndian(m_challenge))), what, info);
    }

private:
    static bool infoReplyOf(const std::vector<std::vector<uint8_t>>& replies, const std::string& what, Info& info)
    {
        if (replies.size() != 1 || typeOf(replies[0]) != 'I' || !readInfo(replies[0], info))
        {
            check(false, what, describe(replies));
            return false;
        }
        check(true, what);
        return true;
    }

    // The challenge of an S2A_CHALLENGE, where the replies are exactly one.
    static bool challengeOf(const std::vector<std::vector<uint8_t>>& replies, uint32_t& challenge)
    {
        if (replies.size() != 1 || typeOf(replies[0]) != 'A' || replies[0].size() != 9)
            return false;
        const std::vector<uint8_t>& reply = replies[0];
        challenge = static_cast<uint32_t>(reply[5]) | (static_cast<uint32_t>(reply[6]) << 8) | (static_cast<uint32_t>(reply[7]) << 16) | (static_cast<uint32_t>(reply[8]) << 24);
        return true;
    }

    static std::vector<uint8_t> replace(const std::vector<uint8_t>& datagram, const std::vector<uint8_t>& from, const std::vector<uint8_t>& to)
    {
        std::vector<uint8_t> result = datagram;
        const auto at = std::ranges::search(result, from);
        if (!at.empty())
            std::ranges::copy(to, at.begin());
        return result;
    }

    // Holds an S2A_INFO against the protocol and, where the host said what it told the library,
    // against that; identities is whether the request left the SteamID and the game ID to be named.
    static void hold(const Info& info, bool identities, const Expected* expected, const std::string& what)
    {
        line(R"(  info: "%s", %s / %s / %s, protocol %u, app %u, %u of %u players, %u bots, %c, %c, password %u, secure %u, version "%s")",
            info.name.c_str(), info.map.c_str(), info.folder.c_str(), info.game.c_str(), static_cast<unsigned>(info.protocol), static_cast<unsigned>(info.appId), static_cast<unsigned>(info.players),
            static_cast<unsigned>(info.maxPlayers), static_cast<unsigned>(info.bots), info.serverType, info.operatingSystem, info.password ? 1U : 0U, info.secure ? 1U : 0U,
            info.version.c_str());
        line("  extra data: flags 0x%02x, game port %u, SteamID %llu, tags \"%s\", game ID %llu", static_cast<unsigned>(info.flags), static_cast<unsigned>(info.gamePort),
            static_cast<unsigned long long>(info.steamId), info.tags.c_str(), static_cast<unsigned long long>(info.gameId));

        std::vector<std::string> differences;
        auto differs = [&](bool different, const char* said)
        {
            if (different)
                differences.emplace_back(said);
        };

        differs((info.flags & ~static_cast<uint8_t>(0xF1)) != 0, "the extra-data flags name bits that do not exist");
        differs((info.flags & 0x20) == 0, "the keywords are not in the reply");
        differs((info.flags & 0x80) == 0 && info.gamePort != 0, "a game port is in the reply that the flags do not name");
        differs(info.serverType != 'd' && info.serverType != 'l', "the server type is neither 'd' nor 'l'");
        differs((info.flags & 0x11) != (identities ? 0x11 : 0x00), identities ? "the SteamID or the game ID is missing" : "the SteamID or the game ID is in it all the same");
        differs(!info.version.empty(), "a version is named where the real client names none");

        if (expected != nullptr)
        {
            differs(info.name != expected->name, "the server name");
            differs(info.map != expected->map, "the map");
            differs(info.folder != expected->folder, "the mod directory");
            differs(info.game != expected->game, "the game description");
            differs(info.tags != expected->tags, "the keywords");
            differs(info.appId != (expected->appId > 0xFFFF ? static_cast<uint16_t>(0) : static_cast<uint16_t>(expected->appId)), "the app id");
            differs(info.gameId != gameIdOf(expected->appId), "the game ID");
            differs(info.protocol != (expected->appId > 199 ? 17 : 48), "the protocol");
            differs(std::cmp_not_equal(info.players, expected->players), "the players");
            differs(std::cmp_not_equal(info.maxPlayers, expected->maxPlayers), "the maximum of players");
            differs(std::cmp_not_equal(info.bots, expected->bots), "the bots");
            differs(info.serverType != 'd', "the server is not said to be dedicated");
            differs(info.password, "the server is said to be passworded");
            differs(info.gamePort != expected->gamePort, "the game port: a shared query port is reported as the game port");
            differs(identities && expected->steamId != 0 && info.steamId != expected->steamId, "the SteamID");
        }
        check(differences.empty(), what, join(differences));
    }

    // A2S_PLAYER: a request with the wrong challenge gets the current one back and nothing else;
    // with the right one, the players.
    void players(const Expected* expected)
    {
        const std::vector<std::vector<uint8_t>>& wrong = send(request(kPlayers, littleEndian(m_challenge ^ 0x55AA55AA)));
        check(wrong.size() == 1 && typeOf(wrong[0]) == 'A', "A2S_PLAYER with a wrong challenge is answered with S2A_CHALLENGE", describe(wrong));

        const std::vector<std::vector<uint8_t>>& right = ask(request(kPlayers, littleEndian(m_challenge)));
        std::vector<Player> players;
        if (right.size() != 1 || typeOf(right[0]) != 'D' || !readPlayers(right[0], players))
        {
            check(false, "A2S_PLAYER with the challenge is answered with S2A_PLAYER, and it reads back", describe(right));
            return;
        }
        check(true, "A2S_PLAYER with the challenge is answered with S2A_PLAYER, and it reads back");

        for (const Player& player : players)
            line("  player: \"%s\", index %u, score %d, %0.0f s in", player.name.c_str(), static_cast<unsigned>(player.index), player.score, player.duration);
        check(std::ranges::all_of(players, [](const Player& player) { return player.index == 0; }), "no player is numbered");
        if (expected != nullptr)
            check(std::cmp_equal(players.size(), expected->players), "as many players as the engine made", std::to_string(players.size()) + " of " + std::to_string(expected->players));
    }

    // A2S_RULES, the same way: one packet, with the count of all the rules up front.
    void rules(const Expected* expected)
    {
        const std::vector<std::vector<uint8_t>>& wrong = send(request(kRules, littleEndian(m_challenge ^ 0x55AA55AA)));
        check(wrong.size() == 1 && typeOf(wrong[0]) == 'A', "A2S_RULES with a wrong challenge is answered with S2A_CHALLENGE", describe(wrong));

        const std::vector<std::vector<uint8_t>>& right = ask(request(kRules, littleEndian(m_challenge)));
        uint16_t count = 0;
        Rules rules;
        if (right.size() != 1 || typeOf(right[0]) != 'E' || !readRules(right[0], count, rules) || count != rules.size())
        {
            check(false, "A2S_RULES with the challenge is answered with one S2A_RULES that counts the rules it carries", describe(right));
            return;
        }
        check(true, "A2S_RULES with the challenge is answered with one S2A_RULES that counts the rules it carries");
        for (const auto& rule : rules)
            line("  rule: %s = %s", rule.first.c_str(), rule.second.c_str());

        if (expected == nullptr)
            return;
        const std::pair<const char*, const char*> said[3] = {{"coop", "0"}, {"deathmatch", "1"}, {"sv_cheats", "0"}};
        for (const auto& keyValue : said)
        {
            const bool there = std::ranges::any_of(rules, [&](const std::pair<std::string, std::string>& rule)
            {
                return rule.first == keyValue.first && rule.second == keyValue.second;
            });
            check(there, std::string("the rule ") + keyValue.first + " = " + keyValue.second + " is there");
        }
    }

    // What is not a query is not answered: shorter than nine bytes, no connectionless header, an
    // unknown type, another key, no NUL behind the key.
    void silence()
    {
        const std::pair<const char*, std::vector<uint8_t>> said[3] =
        {
            {"eight bytes, shorter than the real client's dispatcher looks at", {0xFF, 0xFF, 0xFF, 0xFF, 'U', 0, 0, 0}},
            {"a request without the connectionless header", {0xFF, 0xFF, 0xFF, 0xFE, 'U', 0, 0, 0, 0}},
            {"a request of an unknown type", {0xFF, 0xFF, 0xFF, 0xFF, 'W', 0, 0, 0, 0}},
        };
        for (const auto& entry : said)
            check(send(entry.second).empty(), std::string(entry.first) + " is not answered", describe(m_replies));

        const std::vector<std::vector<uint8_t>>& otherKey = send(infoRequest("Source Engine Querx", littleEndian(m_challenge)));
        check(otherKey.empty(), "another key is not answered", describe(otherKey));

        std::vector<uint8_t> noTerminator = {0xFF, 0xFF, 0xFF, 0xFF, kInfo};
        const char key[] = "Source Engine Query";
        noTerminator.reserve(5 + sizeof key);
        noTerminator.insert(noTerminator.end(), key, key + sizeof key - 1);
        noTerminator.push_back('x');
        const std::vector<std::vector<uint8_t>>& unterminated = send(noTerminator);
        check(unterminated.empty(), "a key without its NUL is not answered", describe(unterminated));
    }

    const UdpSocket& m_socket;
    uint32_t m_address;
    uint16_t m_port;
    WhileWaiting m_whileWaiting;
    std::vector<std::vector<uint8_t>> m_replies;
    uint32_t m_challenge = kNoChallenge;
};

// ---------------------------------------------------------------------------------------
// What the library tells the engine
// ---------------------------------------------------------------------------------------

std::string describeResult(int result)
{
    switch (result)
    {
    case 0: return "None";
    case 1: return "OK";
    case 2: return "Fail";
    case 3: return "NoConnection";
    case 10: return "Busy";
    case 11: return "InvalidState";
    case 12: return "InvalidName";
    case 15: return "AccessDenied";
    case 16: return "Timeout";
    case 18: return "AccountNotFound";
    case 84: return "RateLimitExceeded";
    default: return "EResult " + std::to_string(result);
    }
}

// What the callbacks said, as far as a run cares.
struct Heard
{
    bool connected = false;
    bool policy = false;
    bool policySecure = false;
    bool disconnected = false;
    int disconnectResult = 0;
    int connectFailures = 0;
    std::string lastFailure;
};

void hear(int callback, const uint8_t* bytes, int length, Heard& heard)
{
    auto integer = [&](int at)
    {
        int value = 0;
        if (length >= at + static_cast<int>(sizeof value))
            std::memcpy(&value, bytes + at, sizeof value);
        return value;
    };

    switch (callback)
    {
    case 101:
        line("callback %d SteamServersConnected_t", callback);
        heard.connected = true;
        break;
    case 102:
        if (length >= 5)
        {
            heard.connectFailures++;
            heard.lastFailure = describeResult(integer(0)) + (bytes[4] ? ", still retrying" : ", not retrying any more");
            line("callback 102 SteamServerConnectFailure_t: %s", heard.lastFailure.c_str());
        }
        break;
    case 103:
        if (length >= 4)
        {
            line("callback 103 SteamServersDisconnected_t: %s (%d)", describeResult(integer(0)).c_str(), integer(0));
            heard.disconnected = true;
            heard.disconnectResult = integer(0);
        }
        break;
    case 115:
        if (length >= 1)
        {
            line("callback 115 GSPolicyResponse_t: secure %u", static_cast<unsigned>(bytes[0]));
            heard.policy = true;
            heard.policySecure = bytes[0] != 0;
        }
        break;
    default:
    {
        std::string dump;
        char byte[4];
        for (int i = 0; i < length && i < 32; i++)
        {
            (void)std::snprintf(byte, sizeof byte, "%02x ", bytes[i]);
            dump += byte;
        }
        line("callback %d of %d bytes: %s", callback, length, dump.c_str());
        break;
    }
    }
}

// ---------------------------------------------------------------------------------------
// The host
// ---------------------------------------------------------------------------------------

struct Options
{
    std::string program;
    std::string library;
    std::string sdk;    // steamapi: Valve's steam_api.dll / steam_api64.dll
    uint32_t appId = 70;
    uint16_t port = 27015;
    uint16_t queryPort = 0xFFFF;    // MASTERSERVERUPDATERPORT_USEGAMESOCKETSHARE, what GoldSrc passes
    int interfaceNumber = 15;
    int clientNumber = 23;    // run: the SteamClient version the engine asks for first
    int advertiseSeconds = 30;
    int heartbeatSeconds = 10;
    int logonSeconds = 90;
    int logons = 2;
    bool advertise = true;
    bool cache = false;
    bool trace = false;
    bool steamNotRunning = false;    // steamapi: the user's registry hidden for the init, as where no Steam runs
    std::string name = "TinySteamClient lab: an online check, not a game server";
};

// Whether a class declares a method. The interface classes differ in what they have, and a call to
// what a class lacks does not compile: the question is put to the compiler, for each class.
#define DECLARES(Trait, ...) \
    template<class Of, class = void> struct Trait : std::false_type {}; \
    template<class Of> struct Trait<Of, std::void_t<decltype __VA_ARGS__>> : std::true_type {};

// HandleIncomingPacket and GetNextOutgoingPacket: on the game server from 011 on, and on the master
// server updater before.
DECLARES(DeclaresDatagrams, (std::declval<Of*>()->HandleIncomingPacket(nullptr, 0, 0, 0)))

// What an engine is to the library: a game server interface, the pipe its callbacks come by, and
// the socket of its game port.
template<class GameServer>
class Host
{
public:
    using HandleDatagram = std::function<bool(const void*, int, uint32_t, uint16_t)>;
    using NextPacket = std::function<int(void*, int, uint32_t*, uint16_t*)>;

    Host(GameServer* gameServer, HSteamPipe pipe, BGetCallbackFn getCallback, FreeLastCallbackFn freeCallback, const Options& options)
        : m_gameServer(gameServer), m_pipe(pipe), m_getCallback(getCallback), m_freeCallback(freeCallback), m_options(options),
          m_read([this]
          {
              CallbackMsg_t message = {};
              while (m_getCallback(m_pipe, &message))
              {
                  hear(message.m_iCallback, message.m_pubParam, message.m_cubParam, m_heard);
                  m_freeCallback(m_pipe);
              }
          })
    {
    }

    // A host whose callbacks come pumped: what the SDK's shim dispatches into the objects
    // registered with it lands in heard() as what the library hands out does.
    Host(GameServer* gameServer, std::function<void()> read, const Options& options)
        : m_gameServer(gameServer), m_options(options), m_read(std::move(read))
    {
    }

    // Where the engine of the SDK's flat generation goes with the datagrams of the game port:
    // through the SDK's functions, not straight into the vtable.
    void route(HandleDatagram handle, NextPacket next)
    {
        m_handle = std::move(handle);
        m_next = std::move(next);
    }

    bool open(std::string& error)
    {
        return m_socket.bind(0, m_options.port, error);
    }

    // One frame after another for the time: the datagrams of the socket go to the library, what
    // it answers goes back out, and its callbacks are read.
    void pump(int milliseconds)
    {
        auto until = std::chrono::steady_clock::now() + std::chrono::milliseconds(milliseconds);
        for (;;)
        {
            feed();
            answer();
            read();
            if (std::chrono::steady_clock::now() >= until)
                return;
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
    }

    // Waits until the predicate holds or the time is up; says which.
    bool waitFor(const std::function<bool()>& done, int seconds)
    {
        auto until = std::chrono::steady_clock::now() + std::chrono::seconds(seconds);
        while (!done() && std::chrono::steady_clock::now() < until)
            pump(20);
        return done();
    }

    Heard& heard() { return m_heard; }
    [[nodiscard]] GameServer* gameServer() const { return m_gameServer; }
    [[nodiscard]] int queries() const { return m_received; }
    [[nodiscard]] int answers() const { return m_sent; }

    // A user that is not on Steam, as an engine makes one for a bot.
    CSteamID bot(const char* name)
    {
        CSteamID user = m_gameServer->CreateUnauthenticatedUserConnection();
        m_gameServer->BUpdateUserData(user, name, 0);
        return user;
    }

    // The interval between two heartbeats, through whichever method the version has for it:
    // SetHeartbeatInterval in SteamGameServer011 and 013, SetMasterServerHeartbeatInterval from
    // 014 on. SteamGameServer016 has none; the library keeps its 300 seconds there.
    static constexpr bool setsInterval = !std::is_same_v<GameServer, ISteamGameServer016>;

    void heartbeatInterval(int seconds)
    {
        if constexpr (std::is_same_v<GameServer, ISteamGameServer011> || std::is_same_v<GameServer, ISteamGameServer013>)
            m_gameServer->SetHeartbeatInterval(seconds);
        else if constexpr (setsInterval)
            m_gameServer->SetMasterServerHeartbeatInterval_DEPRECATED(seconds);
    }

private:
    void feed()
    {
        uint8_t buffer[4096];
        uint32_t fromAddress = 0;
        uint16_t fromPort = 0;
        for (;;)
        {
            const int received = m_socket.receive(buffer, sizeof buffer, fromAddress, fromPort, 0);
            if (received <= 0)
                break;
            m_received++;
            if (m_handle)
                m_handle(buffer, received, fromAddress, fromPort);
            else if constexpr (DeclaresDatagrams<GameServer>::value)
                m_gameServer->HandleIncomingPacket(buffer, received, fromAddress, fromPort);
        }
    }

    void answer()
    {
        uint8_t buffer[4096];
        for (;;)
        {
            uint32_t address = 0;
            uint16_t port = 0;
            int length = 0;
            if (m_next)
                length = m_next(buffer, sizeof buffer, &address, &port);
            else if constexpr (DeclaresDatagrams<GameServer>::value)
                length = m_gameServer->GetNextOutgoingPacket(buffer, sizeof buffer, &address, &port);
            if (length <= 0)
                break;
            m_sent++;
            if (!m_socket.sendTo(address, port, std::vector<uint8_t>(buffer, buffer + length)))
                line("could not send a reply of %d bytes to %s:%u", length, describe(address).c_str(), static_cast<unsigned>(port));
        }
    }

    void read()
    {
        m_read();
    }

    GameServer* m_gameServer = nullptr;
    HSteamPipe m_pipe = 0;
    BGetCallbackFn m_getCallback = nullptr;
    FreeLastCallbackFn m_freeCallback = nullptr;
    const Options& m_options;
    UdpSocket m_socket;
    Heard m_heard;
    std::function<void()> m_read;
    HandleDatagram m_handle;
    NextPacket m_next;
    int m_received = 0;
    int m_sent = 0;
};

// ---------------------------------------------------------------------------------------
// Files and environment
// ---------------------------------------------------------------------------------------

std::string directoryOf(const std::string& path)
{
    const size_t at = path.find_last_of("/\\");
    return at == std::string::npos ? std::string(".") : path.substr(0, at);
}

std::string readFile(const std::string& path)
{
    const std::ifstream in(path, std::ios::binary);
    std::ostringstream text;
    text << in.rdbuf();
    return text.str();
}

void setEnvironment(const char* name, const std::string& value)
{
#ifdef _WIN32
    _putenv_s(name, value.c_str());
#else
    setenv(name, value.c_str(), 1);
#endif
}

size_t count(const std::string& text, const char* needle)
{
    size_t total = 0;
    for (size_t at = 0; (at = text.find(needle, at)) != std::string::npos; at += std::strlen(needle))
        total++;
    return total;
}

// What the library says it did, one line of it for each: what went to Steam and what came of it,
// and where its list of CMs came from.
const char* const g_said[] =
{
    "Steam: -> ", "Steam: logged on", "Steam: logon refused", "Steam: logged off", "Steam: attempt ", "CM server list: ",
};

bool has(const std::string& path, const char* text)
{
    return readFile(path).find(text) != std::string::npos;
}

// The library's own log: every line that tells what went to Steam and what came of it, and the
// counts a run is held to.
void reportLog(const std::string& path, const Options& options)
{
    const std::string text = readFile(path);
    check(!text.empty(), "the library wrote its log", path);
    if (text.empty())
        return;

    size_t at = 0;
    while (at < text.size())
    {
        const size_t end = text.find('\n', at);
        const std::string entry = text.substr(at, (end == std::string::npos ? text.size() : end) - at);
        for (const char* needle : g_said)
        {
            const size_t found = entry.find(needle);
            if (found != std::string::npos)
            {
                line("library: %s", entry.c_str() + found);
                break;
            }
        }
        at += entry.size() + 1;
    }

    check(count(text, "Steam: -> GSServerType") == static_cast<size_t>(options.logons), "the logon status went out once per logon",
        std::to_string(count(text, "Steam: -> GSServerType")) + " of " + std::to_string(options.logons));

    // Nobody came in by a connect blob here, so there is no user for a GSPlayerList to name.
    check(count(text, "Steam: -> GSPlayerList") == 0, "no GSPlayerList while no user came in by a connect blob");

    // Where the CMs came from. A CM that does not answer is the network's doing; a logon Steam
    // refuses is not.
    const bool fetched = text.find("CM server list: refreshed from the Web API") != std::string::npos;
    const bool unanswered = text.find("CM server list: the Web API did not answer") != std::string::npos;
    const size_t failed = count(text, " failed with ");
    check(text.find("Steam: logon refused") == std::string::npos, "Steam refused no logon");
    if (fetched)
        check(true, "the list of CMs was fetched from the Web API");
    else if (options.cache)
        skip("the list of CMs from the Web API", "a cache file was kept, and it was not asked for");
    else if (text.find("TINYSTEAM_CMLIST_OFFLINE") != std::string::npos)
        skip("the list of CMs from the Web API", "TINYSTEAM_CMLIST_OFFLINE is set");
    else
        check(unanswered && text.find("Steam: logged on") != std::string::npos, "the built-in CMs carried the logon while the Web API did not answer");
    if (failed > 0)
        line("%zu attempt(s) failed on the way and were gone on from, none refused", failed);

    if (options.advertise)
    {
        // The revisions of the heartbeats: a change while on the list is one of a new revision.
        std::set<std::string> revisions;
        const std::string marker = "Steam: -> AMGameServerUpdate: revision ";
        for (size_t found = text.find(marker); found != std::string::npos; found = text.find(marker, found + marker.size()))
        {
            const size_t start = found + marker.size();
            revisions.insert(text.substr(start, text.find_first_not_of("0123456789", start) - start));
        }
        check(revisions.size() >= 2, "a heartbeat went out, and one of a new revision after the description changed",
            std::to_string(revisions.size()) + " revision(s)");
        check(count(text, "Steam: -> AMGameServerRemove") == 1, "the removal went out with advertising off");
    }
    else
    {
        check(count(text, "Steam: -> AMGameServerUpdate") == 0, "no heartbeat for a server the engine does not advertise");
    }
}

// ---------------------------------------------------------------------------------------
// run
// ---------------------------------------------------------------------------------------

// The public address as an IPv4 number, whatever the version returns.
template<class GameServer>
uint32_t publicIPv4(GameServer* gameServer)
{
    if constexpr (std::is_same_v<GameServer, ISteamGameServer011>)
        return gameServer->GetPublicIP();
    else
        return gameServer->GetPublicIP().m_unIPv4;
}

// The advertise switch: EnableHeartbeats in SteamGameServer011 to 013, SetAdvertiseServerActive
// from 014 on.
template<class GameServer>
void advertise(GameServer* gameServer, bool active)
{
    if constexpr (std::is_same_v<GameServer, ISteamGameServer011> || std::is_same_v<GameServer, ISteamGameServer013>)
        gameServer->EnableHeartbeats(active);
    else
        gameServer->SetAdvertiseServerActive(active);
}

// The server browser's queries: nothing is answered off the list; on it, the sequence of a browser's
// handshake with what the library was told of the server; a heartbeat asked for now, where the
// version has the call; the map changes and the reply names the new one; and nothing again once the
// server leaves the list. list switches the listing, map names the map, force asks a heartbeat now
// (empty where no call of the version does), logPath is where the library's heartbeats are read, and
// restartRequested says whether Steam wants the server restarted, through whichever interface of
// the version has the call. The interval between two heartbeats is set before this, through
// whichever call the version has.
template<class GameServer>
void browse(Host<GameServer>& host, const Options& options, const Expected& expected, const std::function<void(bool)>& list,
            const std::function<void(const char*)>& map, const std::function<void()>& force, const std::string& logPath,
            const std::function<bool()>& restartRequested)
{
    // The probe comes from the machine's own address, which is not loopback to the library: the
    // handshake is asked for as it would be of a stranger.
    const uint32_t local = primaryAddress();
    UdpSocket probeSocket;
    std::string error;
    if (local == kLoopback)
    {
        skip("the server browser queries", "no address but loopback to ask from");
    }
    else if (!probeSocket.bind(local, 0, error))
    {
        check(false, "a socket for the probe", error);
    }
    else
    {
        line("asking the server browser queries from %s", describe(local).c_str());
        Probe probe(probeSocket, local, options.port, [&] { host.pump(10); });

        // Off the list: nothing is answered, unless TINYSTEAM_A2S_ALWAYS says otherwise.
        const char* always = std::getenv("TINYSTEAM_A2S_ALWAYS");
        const std::vector<std::vector<uint8_t>>& off = probe.send(infoRequest("Source Engine Query"));
        if (always != nullptr && always[0] != '\0')
            check(!off.empty(), "TINYSTEAM_A2S_ALWAYS has the queries answered before advertising", describe(off));
        else
            check(off.empty(), "nothing is answered while the engine does not advertise", describe(off));

        if (options.advertise)
        {
            list(true);
            host.pump(300);
            probe.sequence(&expected);

            if (force)
            {
                const std::string marker = "Steam: -> AMGameServerUpdate";
                const size_t before = count(readFile(logPath), marker.c_str());
                force();
                host.pump(1000);
                const size_t after = count(readFile(logPath), marker.c_str());
                check(after > before, "a heartbeat asked for goes out at once", std::to_string(before) + " before, " + std::to_string(after) + " after");
            }

            // Steam answers a heartbeat whose version it does not have for the app with
            // GameServerOutOfDate, which is what WasRestartRequested tells the engine.
            if (restartRequested())
                line("Steam wants the server restarted (WasRestartRequested), as it does of a server of a version it does not know");

            // Half way: the map changes while the server is on the list. The library reports a
            // change of the description with the heartbeat that is due ten seconds after the first
            // of a burst; where the interval was set to less than that, the periodic heartbeat
            // comes sooner and has the new revision all the same, and where the version cannot set
            // it (SteamGameServer016) the time is given.
            const int half = options.advertiseSeconds * 500;
            host.pump(half);
            map("boot_camp");
            host.pump(Host<GameServer>::setsInterval ? half : std::max(half, 12000));
            Info info;
            if (probe.infoReply("the reply after the map changed is an S2A_INFO", info))
                check(info.map == "boot_camp", "the reply names the map set meanwhile", info.map);

            list(false);
            host.pump(300);
            const std::vector<std::vector<uint8_t>>& gone = probe.send(infoRequest("Source Engine Query"));
            check(gone.empty(), "nothing is answered once the engine stops advertising", describe(gone));
        }
    }

    line("%d server browser queries reached the library, %d replies went out", host.queries(), host.answers());
}

// The logon and what follows it, the same for every version: the checks around it, the server
// browser's queries, and the logoffs and logons after, as on map changes. logOn is LogOnAnonymous
// from 011 on and LogOn before; address gives the public address as a number where the version has
// GetPublicIP, and nothing where it has not.
template<class GameServer>
void logOnAndRun(Host<GameServer>& host, const Options& options, const Expected& expected, const std::function<void()>& logOn,
                 const std::function<void()>& afterLogon, const std::function<uint32_t()>& address,
                 const std::function<void(bool)>& list, const std::function<void(const char*)>& map,
                 const std::function<void()>& force, const std::string& logPath, const std::function<bool()>& restartRequested)
{
    GameServer* gameServer = host.gameServer();
    Heard& heard = host.heard();

    check(!gameServer->BLoggedOn(), "not logged on before the logon");
    check(gameServer->GetSteamID().ConvertToUint64() == 0, "no SteamID before the logon");
    if (address)
        check(address() == 0, "no public address before the logon");

    logOn();
    check(host.waitFor([&] { return heard.connected; }, options.logonSeconds),
        "SteamServersConnected_t within " + std::to_string(options.logonSeconds) + " s",
        heard.lastFailure.empty() ? "nothing was heard" : std::to_string(heard.connectFailures) + " failed attempts, the last " + heard.lastFailure);
    if (!heard.connected)
        return;

    const uint64_t steamId = gameServer->GetSteamID().ConvertToUint64();
    const uint32_t publicAddress = address ? address() : 0;
    line("logged on as SteamID %llu, public address %s", static_cast<unsigned long long>(steamId), describe(publicAddress).c_str());
    check(gameServer->BLoggedOn(), "BLoggedOn after the callback");
    check(((steamId >> 52) & 0xF) == 4, "the SteamID is an anonymous game server's", std::to_string((steamId >> 52) & 0xF));
    check((steamId >> 56) == 1, "in the public universe", std::to_string(steamId >> 56));
    if (address)
        check(publicAddress != 0 && publicAddress != kLoopback, "Steam named a public address");
    check(host.waitFor([&] { return heard.policy; }, 10), "GSPolicyResponse_t follows the logon status");
    check(gameServer->BSecure() == heard.policySecure, "BSecure agrees with the policy response");
    if (afterLogon)
        afterLogon();

    browse(host, options, expected, list, map, force, logPath, restartRequested);

    // Leaving, and coming back as on a map change.
    for (int logon = 2; logon <= options.logons; logon++)
    {
        heard.disconnected = false;
        heard.connected = false;
        gameServer->LogOff();
        check(host.waitFor([&] { return heard.disconnected; }, 5), "SteamServersDisconnected_t follows LogOff");
        check(heard.disconnectResult == 1, "with OK", describeResult(heard.disconnectResult));
        check(!gameServer->BLoggedOn(), "BLoggedOn is false after LogOff");

        heard.lastFailure.clear();
        const auto left = std::chrono::steady_clock::now();
        logOn();
        check(host.waitFor([&] { return heard.connected; }, options.logonSeconds), "SteamServersConnected_t on logon number " + std::to_string(logon),
            heard.lastFailure.empty() ? "nothing was heard" : heard.lastFailure);
        if (!heard.connected)
            return;
        line("back on the line %.1f s after the logoff", std::chrono::duration<double>(std::chrono::steady_clock::now() - left).count());
        const uint64_t again = gameServer->GetSteamID().ConvertToUint64();
        check(again != 0, "a SteamID again", again == steamId ? "the same one as before" : "another one than before");
    }

    // The last one ends the way the engine ends it.
    heard.disconnected = false;
    gameServer->LogOff();
    check(host.waitFor([&] { return heard.disconnected; }, 5), "SteamServersDisconnected_t follows the last LogOff");
    check(gameServer->GetSteamID().ConvertToUint64() == 0, "no SteamID after the logoff");
}

const int Bots = 2;    // the users an engine makes for its bots

// What an engine tells the library of its server, in the calls of 011 to 016.
template<class GameServer>
void tell(GameServer* gameServer, Host<GameServer>& host, const Options& options)
{
    gameServer->SetProduct("valve");
    gameServer->SetGameDescription("TinySteamClient lab");
    gameServer->SetModDir("valve");
    gameServer->SetDedicatedServer(true);
    gameServer->SetServerName(options.name.c_str());
    gameServer->SetMapName("crossfire");
    gameServer->SetMaxPlayerCount(8);
    gameServer->SetKeyValue("coop", "0");
    gameServer->SetKeyValue("deathmatch", "1");
    gameServer->SetKeyValue("sv_cheats", "0");
    gameServer->SetGameTags("lab,tinysteam");
    for (int i = 0; i < Bots; i++)
        host.bot("lab bot");
    gameServer->SetBotPlayerCount(Bots);
}

// initialize is false when the SDK's shim has started the library already. afterLogon runs once
// the server is on the line.
template<class GameServer>
void serve(Host<GameServer>& host, const Options& options, bool initialize = true, const std::function<void()>& afterLogon = {})
{
    GameServer* gameServer = host.gameServer();

    if (initialize)
        check(gameServer->InitGameServer(0, options.port, options.queryPort, 0, options.appId, "lab"), "InitGameServer");

    // What an engine tells the library of its server.
    tell(gameServer, host, options);

    Expected expected;
    expected.appId = options.appId;
    expected.gamePort = options.port;
    expected.name = options.name;
    expected.map = "crossfire";
    expected.folder = "valve";
    expected.game = "TinySteamClient lab";
    expected.tags = "lab,tinysteam";
    expected.maxPlayers = 8;
    expected.players = Bots;
    expected.bots = Bots;

    if (options.advertise)
        host.heartbeatInterval(options.heartbeatSeconds);
    logOnAndRun(host, options, expected, [gameServer] { gameServer->LogOnAnonymous(); }, afterLogon,
        [&] { return publicIPv4(gameServer); },
        [&](bool active) { advertise(gameServer, active); },
        [&](const char* map) { gameServer->SetMapName(map); }, {}, std::string(),
        [gameServer] { return gameServer->WasRestartRequested(); });
}

// ---------------------------------------------------------------------------------------
// The game servers before 011
// ---------------------------------------------------------------------------------------

// What an engine of the time calls, behind the names its version gives: the type of the server,
// where 011 has InitGameServer; the status, where it has the setters; the tags under their first
// names; and a user that is not on Steam under the names of 002 and 003. hasAppId says whether the
// type names the app id: from 005 on it does not, and the library takes it from where the real
// client does.
template<class GameServer> struct Before011;

// 004 to 010: the status under one name, and the user of 011.
template<class GameServer> struct From004
{
    static bool status(GameServer* gameServer, int players, int max, int bots, const char* name, const char* map)
    {
        gameServer->UpdateServerStatus(players, max, bots, name, nullptr, map);
        return true;
    }
    static CSteamID user(GameServer* gameServer, const char* name)
    {
        CSteamID user = gameServer->CreateUnauthenticatedUserConnection();
        gameServer->BUpdateUserData(user, name, 0);
        return user;
    }
};

// 005 to 009: the type without the app id, the tags as the game type.
template<class GameServer> struct Before011 : From004<GameServer>
{
    static constexpr bool hasAppId = false;
    static bool type(GameServer* gameServer, AppId_t, uint32_t flags, uint32_t address, uint16_t port, uint16_t query, const char* dir, const char* version)
    {
        return gameServer->BSetServerType(flags, address, port, 0, query, dir, version, false);
    }
    static void tags(GameServer* gameServer, const char* text) { gameServer->SetGameType(text); }
};

// 010: the tags under the name they kept.
template<> struct Before011<ISteamGameServer010> : From004<ISteamGameServer010>
{
    static constexpr bool hasAppId = false;
    static bool type(ISteamGameServer010* gameServer, AppId_t, uint32_t flags, uint32_t address, uint16_t port, uint16_t query, const char* dir, const char* version)
    {
        return gameServer->BSetServerType(flags, address, port, 0, query, dir, version, false);
    }
    static void tags(ISteamGameServer010* gameServer, const char* text) { gameServer->SetGameTags(text); }
};

// 004: the type with the app id.
template<> struct Before011<ISteamGameServer004> : From004<ISteamGameServer004>
{
    static constexpr bool hasAppId = true;
    static bool type(ISteamGameServer004* gameServer, AppId_t app, uint32_t flags, uint32_t address, uint16_t port, uint16_t query, const char* dir, const char* version)
    {
        return gameServer->BSetServerType(static_cast<int32_t>(app), flags, address, port, 0, query, dir, version, false);
    }
    static void tags(ISteamGameServer004* gameServer, const char* text) { gameServer->SetGameType(text); }
};

// 003: everything under the names of the Steam2 era.
template<> struct Before011<ISteamGameServer003>
{
    static constexpr bool hasAppId = true;
    static bool type(ISteamGameServer003* gameServer, AppId_t app, uint32_t flags, uint32_t address, uint16_t port, uint16_t query, const char* dir, const char* version)
    {
        return gameServer->GSSetServerType(static_cast<int32_t>(app), flags, address, port, 0, query, dir, version, false);
    }
    static bool status(ISteamGameServer003* gameServer, int players, int max, int bots, const char* name, const char* map)
    {
        return gameServer->GSUpdateStatus(players, max, bots, name, nullptr, map);
    }
    static void tags(ISteamGameServer003* gameServer, const char* text) { gameServer->GSSetGameType(text); }
    static CSteamID user(ISteamGameServer003* gameServer, const char* name)
    {
        CSteamID user;
        if (gameServer->GSCreateUnauthenticatedUser(&user))
            gameServer->GSSetUserData(user, name, 0);
        return user;
    }
};

// 002: the type under the name that carries the ports.
template<> struct Before011<ISteamGameServer002>
{
    static constexpr bool hasAppId = true;
    static bool type(ISteamGameServer002* gameServer, AppId_t app, uint32_t flags, uint32_t address, uint16_t port, uint16_t query, const char* dir, const char* version)
    {
        return gameServer->GSSetServerType2(static_cast<int32_t>(app), flags, address, port, 0, query, dir, version, false);
    }
    static bool status(ISteamGameServer002* gameServer, int players, int max, int bots, const char* name, const char* map)
    {
        return gameServer->GSUpdateStatus2(players, max, bots, name, nullptr, map);
    }
    static void tags(ISteamGameServer002* gameServer, const char* text) { gameServer->GSSetGameType(text); }
    static CSteamID user(ISteamGameServer002* gameServer, const char* name)
    {
        CSteamID user;
        if (gameServer->GSCreateUnauthenticatedUser(&user))
            gameServer->GSSetUserData(user, name, 0);
        return user;
    }
};

DECLARES(DeclaresPublicAddress, (std::declval<Of*>()->GetPublicIP()))

// The public address as a number where the game server version has GetPublicIP (008 on), and
// nothing where it has not: what logOnAndRun is asked for it.
template<class GameServer>
std::function<uint32_t()> publicAddress(GameServer* gameServer)
{
    if constexpr (DeclaresPublicAddress<GameServer>::value)
        return [gameServer] { return gameServer->GetPublicIP(); };
    else
        return {};
}

// What an engine of the time does with the game server and the master server updater: the type of
// its server, what the updater is told of it, the logon of no credentials, the listing through the
// updater's switch and the map change through the status, and leaving the list through
// NotifyShutdown. The datagrams of the game port go through the updater, as the engine sent them.
template<class GameServer>
void serveOld(Host<GameServer>& host, ISteamMasterServerUpdater* updater, const Options& options, const std::string& logPath)
{
    GameServer* gameServer = host.gameServer();
    using Old = Before011<GameServer>;

    // Dedicated and secure: an engine of the time's flags for a server on the internet.
    const uint32_t flags = 0x4 | 0x2;
    check(Old::type(gameServer, Old::hasAppId ? options.appId : 0, flags, 0, options.port, options.queryPort, "valve", "lab"),
          Old::hasAppId ? "the type of the server is taken, with the app id" : "the type of the server is taken, without the app id");

    updater->SetBasicServerData(0, true, "", "valve", "TinySteamClient lab", 8, false, "valve");
    updater->SetKeyValue("coop", "0");
    updater->SetKeyValue("deathmatch", "1");
    updater->SetKeyValue("sv_cheats", "0");
    for (int i = 0; i < Bots; i++)
    {
        const CSteamID user = Old::user(gameServer, "lab bot");
        check(user.ConvertToUint64() != 0, "a user that is not on Steam, as an engine makes one for a bot", std::to_string(user.ConvertToUint64()));
    }
    check(Old::status(gameServer, 0, 8, Bots, options.name.c_str(), "crossfire"), "the status of the server is taken");
    Old::tags(gameServer, "lab,tinysteam");

    char address[64] = {};
    check(!updater->AddMasterServer("127.0.0.1:27011") && !updater->RemoveMasterServer("127.0.0.1:27011")
          && updater->GetNumMasterServers() == 0 && updater->GetMasterServerAddress(0, address, sizeof address) == 0,
          "the master server addresses answer false and 0, as the real client does");

    Expected expected;
    expected.appId = options.appId;
    expected.gamePort = options.port;
    expected.name = options.name;
    expected.map = "crossfire";
    expected.folder = "valve";
    expected.game = "TinySteamClient lab";
    expected.tags = "lab,tinysteam";
    expected.maxPlayers = 8;
    expected.players = Bots;
    expected.bots = Bots;

    if (options.advertise)
        updater->SetHeartbeatInterval(options.heartbeatSeconds);
    logOnAndRun(host, options, expected, [gameServer] { gameServer->LogOn(); }, {}, publicAddress(gameServer),
        [updater](bool active) { if (active) updater->SetActive(true); else updater->NotifyShutdown(); },
        [&](const char* map) { Old::status(gameServer, 0, 8, Bots, options.name.c_str(), map); },
        [updater] { updater->ForceHeartbeat(); }, logPath,
        [updater] { return updater->WasRestartRequested(); });
}

// What a run wants of the environment: the library's log goes next to this program unless the
// environment names one, the trace of every message Steam sends only on request, and the list of
// CMs is not the one cached from a run before unless --cache says so. The library reads the
// variables when it is loaded, which is why they are set here and not in main. Where the log went.
std::string prepare(const Options& options)
{
    std::string logPath;
    if (std::getenv("TINYSTEAM_LOG") == nullptr)
    {
        logPath = directoryOf(options.program) + "/tinysteam-lab.log";
        (void)std::remove(logPath.c_str());
        setEnvironment("TINYSTEAM_LOG", logPath);
    }

    std::string listPath;
    if (std::getenv("TINYSTEAM_CMLIST") == nullptr)
    {
        listPath = directoryOf(options.program) + "/tinysteam-lab-cmlist.bin";
        if (!options.cache)
            (void)std::remove(listPath.c_str());
        setEnvironment("TINYSTEAM_CMLIST", listPath);
    }
    if (options.trace)
        setEnvironment("TINYSTEAM_TRACE_MSGS", "1");
    // SteamGameServer005 to 010 name no app id: the engine of the time had steam_appid.txt, and the
    // library resolves it as the real client does. The variable stands in for the file.
    if (options.interfaceNumber >= 5 && options.interfaceNumber <= 10 && options.appId != 0 && std::getenv("TINYSTEAM_APPID") == nullptr)
        setEnvironment("TINYSTEAM_APPID", std::to_string(options.appId));
    return logPath;
}

#define NAME_OF(Interface, Name) Name,

// ---------------------------------------------------------------------------------------
// run: every client version, every game server version
// ---------------------------------------------------------------------------------------

const char* const g_clientVersions[] = { TINYSTEAM_CLIENT_VERSIONS(NAME_OF) };
const char* const g_gameServerVersions[] = { TINYSTEAM_GAMESERVER_VERSIONS(NAME_OF) };
static_assert(sizeof(g_clientVersions) / sizeof(g_clientVersions[0]) == 18, "SteamClient006 to 023, in the order of their numbers");
static_assert(sizeof(g_gameServerVersions) / sizeof(g_gameServerVersions[0]) == 15, "SteamGameServer002 to 016, in the order of their numbers");

// The accessors a client class declares.
DECLARES(DeclaresUserWithoutType, (std::declval<Of*>()->CreateLocalUser(static_cast<HSteamPipe*>(nullptr))))
DECLARES(DeclaresGeneric, (std::declval<Of*>()->GetISteamGenericInterface(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresUpdater, (std::declval<Of*>()->GetISteamMasterServerUpdater(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresVac, (std::declval<Of*>()->GetIVAC(HSteamUser())))
DECLARES(DeclaresUniverseName, (std::declval<Of*>()->GetUniverseName(k_EUniversePublic)))
DECLARES(DeclaresBilling, (std::declval<Of*>()->GetISteamBilling(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresContentServer, (std::declval<Of*>()->GetISteamContentServer(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresServerStats, (std::declval<Of*>()->GetISteamGameServerStats(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresHttp, (std::declval<Of*>()->GetISteamHTTP(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresApps, (std::declval<Of*>()->GetISteamApps(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresNetworking, (std::declval<Of*>()->GetISteamNetworking(HSteamUser(), HSteamPipe(), static_cast<const char*>(nullptr))))
DECLARES(DeclaresInit, (std::declval<Of*>()->InitGameServer(0, 0, 0, 0, 0, nullptr)))

// The game server versions before 011 are the ones without InitGameServer.
template<class GameServer>
inline constexpr bool IsBefore011 = !DeclaresInit<GameServer>::value;

// The user of a game server: through CreateLocalUser as the version declares it.
template<class Client, class = void>
struct LocalUser
{
    static HSteamUser of(Client* client, HSteamPipe* pipe)
    {
        return client->CreateLocalUser(pipe, k_EAccountTypeGameServer);
    }
};

// 006 and 007 name no account type: the library gives the game server's.
template<class Client>
struct LocalUser<Client, std::void_t<decltype(std::declval<Client*>()->CreateLocalUser(static_cast<HSteamPipe*>(nullptr)))>>
{
    static HSteamUser of(Client* client, HSteamPipe* pipe)
    {
        return client->CreateLocalUser(pipe);
    }
};

// The updater of the game servers before 011: through the accessor of the versions that have one,
// by name through the generic accessor of the others.
template<class Client>
ISteamMasterServerUpdater* updaterOf(Client* client, HSteamUser user, HSteamPipe pipe)
{
    if constexpr (DeclaresUpdater<Client>::value)
        return client->GetISteamMasterServerUpdater(user, pipe, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION);
    else if constexpr (DeclaresGeneric<Client>::value)
        return static_cast<ISteamMasterServerUpdater*>(client->GetISteamGenericInterface(user, pipe, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION));
    else
        return nullptr;
}

// What a client version hands out, asked through the accessors its class has: every game server
// version and every utils version, the updater, the user of SDK 1.34, and nothing for versions out
// of range or interfaces not served. On a pipe and user of its own, which are released again. The
// checks print when they fail; the line at the end gives the count.
template<class Client>
void sweep(const char* version, CreateInterfaceFn createInterface)
{
    const int passed = g_passed;
    const int failed = g_failed;

    int status = -1;
    auto* client = static_cast<Client*>(createInterface(version, &status));
    if (!quiet(client != nullptr && status == 0, std::string(version) + " is served"))
        return;

    HSteamPipe pipe = client->CreateSteamPipe();
    const HSteamUser user = LocalUser<Client>::of(client, &pipe);
    if (!quiet(user != 0, std::string("a game server user is created through ") + version))
        return;

#define ASKED(Interface, Name)                                                                                   \
    {                                                                                                            \
        auto* server = reinterpret_cast<Interface*>(client->GetISteamGameServer(user, pipe, Name));    /* NOLINT(bugprone-macro-parentheses) */ \
        quiet(server != nullptr && !server->BLoggedOn(), std::string(Name) + " through " + version);             \
    }
    TINYSTEAM_GAMESERVER_VERSIONS(ASKED)
#undef ASKED
    quiet(client->GetISteamGameServer(user, pipe, "SteamGameServer017") == nullptr, std::string("no SteamGameServer017 through ") + version);

    for (int number = 1; number <= 11; number++)
    {
        const std::string name = "SteamUtils" + threeDigits(number);
        // Nothing is asked of the object: its vtable is the one of the version asked for, which
        // ISteamUtils's methods would not read aright.
        quiet(client->GetISteamUtils(pipe, name.c_str()) != nullptr, name + " through " + version);
    }
    quiet(client->GetISteamUtils(pipe, "SteamUtils012") == nullptr, std::string("no SteamUtils012 through ") + version);

    quiet(updaterOf(client, user, pipe) != nullptr, std::string("SteamMasterServerUpdater001 through ") + version);
    if constexpr (DeclaresUpdater<Client>::value)
        quiet(client->GetISteamMasterServerUpdater(user, pipe, "SteamMasterServerUpdater002") == nullptr,
              std::string("no SteamMasterServerUpdater002 through ") + version);

    if constexpr (DeclaresGeneric<Client>::value)
    {
#define BY_NAME(Interface, Name)                                                                                 \
        {                                                                                                        \
            const void* byName = client->GetISteamGenericInterface(user, pipe, Name);                          \
            quiet(byName != nullptr && byName == client->GetISteamGameServer(user, pipe, Name),                  \
                  std::string(Name) + " by name through " + version);                                            \
        }
        TINYSTEAM_GAMESERVER_VERSIONS(BY_NAME)
#undef BY_NAME
        quiet(client->GetISteamGenericInterface(user, pipe, "SteamUtils005") == client->GetISteamUtils(pipe, "SteamUtils005"),
              std::string("SteamUtils005 by name through ") + version);
        quiet(client->GetISteamGenericInterface(user, pipe, STEAMUSER016_INTERFACE_VERSION) != nullptr,
              std::string("SteamUser016 by name through ") + version);
        quiet(client->GetISteamGenericInterface(user, pipe, "SteamFriends016") == nullptr,
              std::string("no SteamFriends016 by name through ") + version);
    }

    if constexpr (DeclaresVac<Client>::value)
        quiet(client->GetIVAC(user) == nullptr, std::string("no VAC through ") + version);
    if constexpr (DeclaresUniverseName<Client>::value)
        quiet(std::strcmp(client->GetUniverseName(k_EUniversePublic), "Public") == 0
                  && std::strcmp(client->GetUniverseName(k_EUniverseDev), "Dev") == 0
                  && std::strcmp(client->GetUniverseName(static_cast<EUniverse>(99)), "Unknown") == 0,
              std::string("the universes are named through ") + version);
    if constexpr (DeclaresBilling<Client>::value)
        quiet(client->GetISteamBilling(user, pipe, "") == nullptr, std::string("no billing through ") + version);
    if constexpr (DeclaresContentServer<Client>::value)
        quiet(client->GetISteamContentServer(user, pipe, "") == nullptr, std::string("no content server through ") + version);
    if constexpr (DeclaresServerStats<Client>::value)
        quiet(client->GetISteamGameServerStats(user, pipe, STEAMGAMESERVERSTATS001_INTERFACE_VERSION) != nullptr,
              std::string("SteamGameServerStats001 through ") + version);
    if constexpr (DeclaresHttp<Client>::value)
        quiet(client->GetISteamHTTP(user, pipe, STEAMHTTP002_INTERFACE_VERSION) != nullptr, std::string("STEAMHTTP_INTERFACE_VERSION002 through ") + version);
    if constexpr (DeclaresApps<Client>::value)
        quiet(client->GetISteamApps(user, pipe, STEAMAPPS005_INTERFACE_VERSION) != nullptr, std::string("STEAMAPPS_INTERFACE_VERSION005 through ") + version);
    if constexpr (DeclaresNetworking<Client>::value)
        quiet(client->GetISteamNetworking(user, pipe, STEAMNETWORKING005_INTERFACE_VERSION) != nullptr,
              std::string("STEAMNETWORKING_INTERFACE_VERSION005 through ") + version);
    quiet(client->GetISteamUser(user, pipe, STEAMUSER016_INTERFACE_VERSION) != nullptr && client->GetISteamUser(user, pipe, "SteamUser017") == nullptr,
          std::string("SteamUser016, and no SteamUser017, through ") + version);
    quiet(client->GetISteamFriends(user, pipe, "SteamFriends016") == nullptr && client->GetISteamMatchmaking(user, pipe, "SteamMatchmaking016") == nullptr,
          std::string("no friends or matchmaking through ") + version);

    line("%s: %d checks, %d failed", version, g_passed - passed, g_failed - failed);
    client->ReleaseUser(pipe, user);
    quiet(client->BReleaseSteamPipe(pipe), std::string("the pipe is released through ") + version);
}

// The run through the game server of 011 on.
template<class Client, class GameServer>
void runHost(Client*, Host<GameServer>& host, HSteamUser, HSteamPipe, const Options& options, const std::string&, std::false_type)
{
    serve(host, options);
}

// The run through the game servers before 011, with the master server updater: its datagrams of
// the game port go through the updater, as the engine of the time sent them.
template<class Client, class GameServer>
void runHost(Client* client, Host<GameServer>& host, HSteamUser user, HSteamPipe pipe, const Options& options, const std::string& logPath, std::true_type)
{
    ISteamMasterServerUpdater* updater = updaterOf(client, user, pipe);
    check(updater != nullptr, "SteamMasterServerUpdater001 is served");
    if (updater == nullptr)
        return;

    host.route(
        [updater](const void* data, int size, uint32_t address, uint16_t port) { return updater->HandleIncomingPacket(data, size, address, port) != 0; },
        [updater](void* out, int max, uint32_t* address, uint16_t* port) { return updater->GetNextOutgoingPacket(out, max, address, port); });
    serveOld(host, updater, options, logPath);
}

// The online check through one client version and one game server version, as an engine built
// against the two runs: the one hands out the other through its accessor. Before 011 the engine
// works through the master server updater as well.
template<class Client, class GameServer, bool Before011>
void play(Client* client, HSteamUser user, HSteamPipe pipe, const char* gameServerVersion, BGetCallbackFn getCallback,
          FreeLastCallbackFn freeCallback, const Options& options, const std::string& logPath)
{
    auto* gameServer = reinterpret_cast<GameServer*>(client->GetISteamGameServer(user, pipe, gameServerVersion));
    check(gameServer != nullptr, std::string(gameServerVersion) + " is served");
    if (gameServer == nullptr)
        return;

    Host<GameServer> host(gameServer, pipe, getCallback, freeCallback, options);
    std::string error;
    if (!host.open(error))
        check(false, "the game port's UDP socket", error);
    else
        runHost(client, host, user, pipe, options, logPath, std::integral_constant<bool, Before011>());
}

template<class Client>
int runClientVersion(Library& library, const Options& options, const std::string& logPath)
{
    auto createInterface = reinterpret_cast<CreateInterfaceFn>(library.symbol("CreateInterface"));
    auto getCallback = reinterpret_cast<BGetCallbackFn>(library.symbol("Steam_BGetCallback"));
    auto freeCallback = reinterpret_cast<FreeLastCallbackFn>(library.symbol("Steam_FreeLastCallback"));
    const char* version = g_clientVersions[options.clientNumber - 6];
    const char* gameServerVersion = g_gameServerVersions[options.interfaceNumber - 2];

    int status = -1;
    auto* client = static_cast<Client*>(createInterface(version, &status));
    check(client != nullptr && status == 0, std::string(version) + " is served");
    if (client == nullptr)
        return 2;
    check(createInterface("SteamClient099", &status) == nullptr && status != 0, "an interface version out of range is refused");
    check(createInterface(STEAMMASTERSERVERUPDATER_INTERFACE_VERSION, &status) != nullptr && status == 0, "SteamMasterServerUpdater001 is served by CreateInterface");

    HSteamPipe pipe = client->CreateSteamPipe();
    const HSteamUser user = LocalUser<Client>::of(client, &pipe);
    check(user != 0, "a game server user is created");
    if (user == 0)
        return 2;
    line("the engine asks for %s, and %s through it", gameServerVersion, version);

#define PLAY_VERSION(Interface, Name)                                                                            \
    if (std::strcmp(gameServerVersion, Name) == 0)                                                              \
    {                                                                                                            \
        play<Client, Interface, IsBefore011<Interface>>(client, user, pipe, gameServerVersion, getCallback, freeCallback, options, logPath);    /* NOLINT(bugprone-macro-parentheses) */ \
        return finish(client, pipe, user, options, logPath);                                                     \
    }
    TINYSTEAM_GAMESERVER_VERSIONS(PLAY_VERSION)
#undef PLAY_VERSION
    check(false, "a game server version the lab knows", gameServerVersion);
    return finish(client, pipe, user, options, logPath);
}

// What the shutdown of an engine does: the user goes, and the pipe with it. The library asks for
// its list of CMs in the background and takes its time about it; what came of that is waited for,
// as it is part of what the run is to show.
template<class Client>
int finish(Client* client, HSteamPipe pipe, HSteamUser user, const Options& options, const std::string& logPath)
{
    if (has(logPath, "CM server list: asking the Web API"))
    {
        auto until = std::chrono::steady_clock::now() + std::chrono::seconds(60);
        while (!has(logPath, "refreshed from the Web API") && !has(logPath, "the Web API did not answer") && !has(logPath, "TINYSTEAM_CMLIST_OFFLINE")
            && !has(logPath, "CM server list: refresh failed") && std::chrono::steady_clock::now() < until)
            std::this_thread::sleep_for(std::chrono::milliseconds(500));
    }

    client->ReleaseUser(pipe, user);
    client->BReleaseSteamPipe(pipe);
    if (!logPath.empty())
        reportLog(logPath, options);
    return summary();
}

int run(const Options& options)
{
    const std::string logPath = prepare(options);

    Library library;
    std::string error;
    if (!library.open(options.library, error))
    {
        line("could not load %s: %s", options.library.c_str(), error.c_str());
        return 2;
    }
    line("loaded %s", options.library.c_str());

    if (library.symbol("CreateInterface") == nullptr || library.symbol("Steam_BGetCallback") == nullptr
        || library.symbol("Steam_FreeLastCallback") == nullptr)
    {
        line("the entry points an engine's shim resolves are not all there");
        return 2;
    }

    // What every client version hands out, one pipe and user after the other, before the run of the
    // version asked for.
#define ONE(Interface, Name) sweep<Interface>(Name, reinterpret_cast<CreateInterfaceFn>(library.symbol("CreateInterface")));
    TINYSTEAM_CLIENT_VERSIONS(ONE)
#undef ONE

    using RunFn = int (*)(Library&, const Options&, const std::string&);
#define ENTRY(Interface, Name) runClientVersion<Interface>,
    const RunFn byVersion[] = { TINYSTEAM_CLIENT_VERSIONS(ENTRY) };
#undef ENTRY
    return byVersion[options.clientNumber - 6](library, options, logPath);
}

// ---------------------------------------------------------------------------------------
// steamapi: through Valve's own steam_api
// ---------------------------------------------------------------------------------------

// Callback structs are packed to 4 bytes where 32-bit Windows aligns uint64 to 4, so the size of
// SteamServerConnectFailure_t, an EResult and a bool, differs with the word size.
const int kConnectFailureBytes = sizeof(void*) == 4 ? 5 : 8;

// CCallbackBase as steam_api_common.h declares it: the SDK's shim dispatches into Run. Of the
// flags, k_ECallbackFlagsGameServer (2) marks a callback of the game server, the only kind
// SteamGameServer_RunCallbacks runs - what STEAM_GAMESERVER_CALLBACK arranges with a
// CCallback<> whose game server parameter is true.
struct SdkCallback
{
    virtual void Run(void* pvParam) = 0;
    virtual void Run(void* pvParam, bool bIOFailure, SteamAPICall_t hSteamAPICall) = 0;
    virtual int GetCallbackSizeBytes() = 0;
    uint8 m_nCallbackFlags = 0;
    int m_iCallback = 0;
};

// One registered callback, telling the Heard of the run what came.
struct Sink : SdkCallback
{
    Heard* target;
    int bytes;
    int count = 0;

    Sink(int callback, int size, Heard& heard) : target(&heard), bytes(size)
    {
        m_nCallbackFlags = 2;
        m_iCallback = callback;
    }

    void Run(void* pvParam) override
    {
        count++;
        if (pvParam != nullptr)
            hear(m_iCallback, static_cast<const uint8_t*>(pvParam), bytes, *target);
    }
    void Run(void* pvParam, bool, SteamAPICall_t) override { Run(pvParam); }
    int GetCallbackSizeBytes() override { return bytes; }
};

// Valve's steam_api.dll or steam_api64.dll, loaded where an engine links it. Two generations are
// told apart by their entry points:
//   Steamworks SDK 1.58 on   SteamInternal_GameServer_Init_V2. The interfaces come through
//                            accessors named for their version (SteamAPI_SteamGameServer_v015),
//                            and every method has a flat function that jumps into its slot.
//   Steamworks SDK 1.34      SteamGameServer_Init. The interfaces come through SteamGameServer
//                            and SteamGameServerUtils, and the engine calls the methods itself.
class Sdk
{
public:
    bool open(const std::string& path, std::string& error)
    {
        if (!m_library.open(path, error))
            return false;

        if (m_library.symbol("SteamInternal_GameServer_Init_V2") != nullptr)
        {
            m_flat = true;
            m_gameServerNumber = accessorNumber("SteamAPI_SteamGameServer_v");
            m_utilsNumber = accessorNumber("SteamAPI_SteamGameServerUtils_v");
            if (m_gameServerNumber < 11 || m_gameServerNumber > 16 || m_utilsNumber < 1 || m_utilsNumber > 11)
                error = "its accessors name game server version " + threeDigits(m_gameServerNumber) + " and utils version "
                    + threeDigits(m_utilsNumber) + ", which this program does not declare";
        }
        else if (m_library.symbol("SteamGameServer_Init") == nullptr)
        {
            error = "neither SteamInternal_GameServer_Init_V2 nor SteamGameServer_Init is in it";
        }
        return error.empty();
    }

    // What the start of an engine does: the SDK's shim asks for every interface it insists on,
    // beside the game server, and lets the library start the server. The server mode is 2,
    // authenticate the users who connect. The later generation is given the version string and
    // answers an error text; the 1.34 one takes the port of the master server updater before the
    // game port, which Half-Life's engine passes along with the game port and 0xFFFF for the query
    // port, the socket the game shares.
    bool init(uint16_t gamePort, uint16_t queryPort, std::string& error)
    {
        if (m_flat)
        {
            std::array<char, 1024> message = {};
            auto init = reinterpret_cast<int (*)(uint32_t, uint16_t, uint16_t, int, const char*, const char*, char*, int)>(
                m_library.symbol("SteamInternal_GameServer_Init_V2"));
            const std::string version = std::string("SteamGameServer") + threeDigits(m_gameServerNumber);
            const int result = init(0, gamePort, queryPort, 2, version.c_str(), nullptr, message.data(), static_cast<int>(message.size()));
            error = "result " + std::to_string(result) + ": " + message.data();
            return result == 0;
        }

        auto init = reinterpret_cast<bool (*)(uint32_t, uint16_t, uint16_t, uint16_t, int, const char*)>(m_library.symbol("SteamGameServer_Init"));
        const bool started = init(0, gamePort, gamePort, queryPort, 2, STEAMGAMESERVER011_INTERFACE_VERSION);
        error = "it returned false";
        return started;
    }

    [[nodiscard]] bool flatGeneration() const { return m_flat; }
    [[nodiscard]] int gameServerNumber() const { return m_gameServerNumber; }
    [[nodiscard]] int utilsNumber() const { return m_utilsNumber; }

    // What the accessors hand out, as they hand it out: an interface pointer.
    [[nodiscard]] void* gameServer() const
    {
        return accessor(m_flat ? "SteamAPI_SteamGameServer_v" + threeDigits(m_gameServerNumber) : std::string("SteamGameServer"));
    }

    [[nodiscard]] void* utils() const
    {
        return accessor(m_flat ? "SteamAPI_SteamGameServerUtils_v" + threeDigits(m_utilsNumber) : std::string("SteamGameServerUtils"));
    }

    // A flat function of the later generation: a jump into a slot of the game server's vtable.
    void* flat(const char* method) const
    {
        return m_library.symbol((std::string("SteamAPI_ISteamGameServer_") + method).c_str());
    }

    void registerCallback(SdkCallback* callback)
    {
        if (void* fn = m_library.symbol("SteamAPI_RegisterCallback"); fn != nullptr)
            reinterpret_cast<void (*)(SdkCallback*, int)>(fn)(callback, callback->m_iCallback);
    }

    void runCallbacks()
    {
        if (void* fn = m_library.symbol("SteamGameServer_RunCallbacks"); fn != nullptr)
            reinterpret_cast<void (*)()>(fn)();
    }

    void shutdown()
    {
        if (void* fn = m_library.symbol("SteamGameServer_Shutdown"); fn != nullptr)
            reinterpret_cast<void (*)()>(fn)();
    }

private:
    [[nodiscard]] void* accessor(const std::string& name) const
    {
        const auto get = reinterpret_cast<void* (*)()>(m_library.symbol(name.c_str()));
        return get != nullptr ? get() : nullptr;
    }

    // The version number in the first accessor there is, from the newest down.
    [[nodiscard]] int accessorNumber(const std::string& prefix) const
    {
        for (int number = 20; number >= 1; number--)
        {
            if (m_library.symbol((prefix + threeDigits(number)).c_str()) != nullptr)
                return number;
        }
        return 0;
    }

    Library m_library;
    bool m_flat = false;
    int m_gameServerNumber = 11;    // the 1.34 generation: SteamGameServer011 and SteamUtils005
    int m_utilsNumber = 5;
};

#ifdef _WIN32
// The path of a module the process has loaded; empty when it has not.
std::wstring modulePath(const wchar_t* name)
{
    HMODULE module = GetModuleHandleW(name);
    wchar_t path[MAX_PATH] = {};
    if (module != nullptr)
        GetModuleFileNameW(module, path, MAX_PATH);
    return path;
}

// While Steam runs it names its client in HKCU\Software\Valve\Steam\ActiveProcess, and the
// SDK's shim of 1.34 loads that one before it looks for a steamclient.dll of its own. For the init
// of the SDK's shim, this stands an empty key of its own in for the user's registry, as it is on a
// machine where Steam does not run; it is dropped again as soon as the init is over.
class HiddenRegistry
{
public:
    HiddenRegistry(const HiddenRegistry&) = delete;
    HiddenRegistry& operator=(const HiddenRegistry&) = delete;
    HiddenRegistry(HiddenRegistry&&) = delete;
    HiddenRegistry& operator=(HiddenRegistry&&) = delete;

    explicit HiddenRegistry(bool hide)
    {
        if (!hide)
            return;
        HKEY key = nullptr;
        if (RegCreateKeyExW(HKEY_CURRENT_USER, L"Software\\TinySteamClient\\lab-registry", 0, nullptr, REG_OPTION_VOLATILE, KEY_READ, nullptr, &key, nullptr)
                != ERROR_SUCCESS
            || RegOverridePredefKey(HKEY_CURRENT_USER, key) != ERROR_SUCCESS)
        {
            line("the user's registry could not be hidden from this process; the SDK's shim finds the Steam that runs, if one does");
            if (key != nullptr)
                RegCloseKey(key);
            return;
        }
        m_key = key;
        line("the user's registry is hidden from this process for the init, as on a machine where Steam does not run");
    }

    ~HiddenRegistry() { show(); }

    void show()
    {
        if (m_key == nullptr)
            return;
        RegOverridePredefKey(HKEY_CURRENT_USER, nullptr);
        RegCloseKey(m_key);
        m_key = nullptr;
        RegDeleteKeyW(HKEY_CURRENT_USER, L"Software\\TinySteamClient\\lab-registry");
        RegDeleteKeyW(HKEY_CURRENT_USER, L"Software\\TinySteamClient");    // fails while anything else is in it
    }

private:
    HKEY m_key = nullptr;
};
#endif

// What the library says it was asked for, as far as the SDK's shim is concerned: every name it
// asked for, each told served or not, and what it reported missing.
void reportAsks(const std::string& logPath)
{
    std::vector<std::string> missing;
    const std::string text = readFile(logPath);
    size_t at = 0;
    while (at < text.size())
    {
        const size_t end = text.find('\n', at);
        const std::string entry = text.substr(at, (end == std::string::npos ? text.size() : end) - at);
        for (const char* needle : { "shim asks for \"", "shim reports \"" })
        {
            const size_t found = entry.find(needle);
            if (found != std::string::npos)
            {
                line("library: %s", entry.c_str() + found);
                const bool served = entry.find(": served", found) != std::string::npos;
                const bool asked = std::strcmp(needle, "shim asks for \"") == 0;
                if (!served || !asked)
                {
                    const size_t quote = entry.find('"', found + strlen(needle));
                    missing.push_back(quote != std::string::npos ? entry.substr(found, quote - found + 1) : entry.substr(found));
                }
            }
        }
        at += entry.size() + 1;
    }
    check(missing.empty(), "every interface the SDK's shim asked the library for was there", join(missing));
}

// The run, for whichever game server version the SDK's shim hands out.
template<class GameServer>
void throughSdk(Sdk& sdk, const Options& options)
{
    auto* gameServer = reinterpret_cast<GameServer*>(sdk.gameServer());
    check(gameServer != nullptr, "the SDK's shim hands out the game server");
    if (gameServer == nullptr)
        return;

    // GetAppID is where the version asked for has it: the slot after GetCurrentBatteryPower in
    // SteamUtils011, one on before.
    void* utils = sdk.utils();
    check(utils != nullptr, "the SDK's shim hands out SteamUtils");
    if (utils != nullptr)
    {
        const uint32_t appId = sdk.utilsNumber() <= 10 ? reinterpret_cast<ISteamUtils010*>(utils)->GetAppID()
                                                       : static_cast<ISteamUtils*>(utils)->GetAppID();
        check(appId == options.appId, "GetAppID through SteamUtils" + threeDigits(sdk.utilsNumber()) + " is " + std::to_string(options.appId),
            std::to_string(appId));
    }

    Host<GameServer> host(gameServer, [&] { sdk.runCallbacks(); }, options);
    Sink connected(101, 1, host.heard());
    Sink connectFailure(102, kConnectFailureBytes, host.heard());
    Sink disconnected(103, 4, host.heard());
    Sink policy(115, 1, host.heard());
    for (SdkCallback* sink : { static_cast<SdkCallback*>(&connected), static_cast<SdkCallback*>(&connectFailure),
                                static_cast<SdkCallback*>(&disconnected), static_cast<SdkCallback*>(&policy) })
        sdk.registerCallback(sink);

    std::function<void()> afterLogon;
    if (sdk.flatGeneration())
    {
        // The engine of this generation goes through the flat functions, and so do the datagrams
        // of the game port. What a method returns through a hidden pointer - a CSteamID, a
        // SteamIPAddress_t - a flat function hands back by value, as a number or a struct: the two
        // are held against each other once the server is on the line.
        auto handle = reinterpret_cast<bool (*)(void*, const void*, int, uint32_t, uint16_t)>(sdk.flat("HandleIncomingPacket"));
        auto next = reinterpret_cast<int (*)(void*, void*, int, uint32_t*, uint16_t*)>(sdk.flat("GetNextOutgoingPacket"));
        check(handle != nullptr && next != nullptr, "the flat functions of the socket sharing are there");
        host.route(
            [handle, gameServer](const void* data, int length, uint32_t address, uint16_t port)
            {
                return handle(gameServer, data, length, address, port) != 0;
            },
            [next, gameServer](void* out, int capacity, uint32_t* address, uint16_t* port)
            {
                return next(gameServer, out, capacity, address, port);
            });

        auto steamId = reinterpret_cast<uint64_t (*)(void*)>(sdk.flat("GetSteamID"));
        auto publicIp = reinterpret_cast<SteamIPAddress_t (*)(void*)>(sdk.flat("GetPublicIP"));
        afterLogon = [gameServer, steamId, publicIp]
        {
            check(steamId(gameServer) == gameServer->GetSteamID().ConvertToUint64(), "SteamAPI_ISteamGameServer_GetSteamID agrees with the method");
            const SteamIPAddress_t address = publicIp(gameServer);
            check(address.m_unIPv4 == publicIPv4(gameServer), "SteamAPI_ISteamGameServer_GetPublicIP agrees with the method");
        };
    }

    std::string error;
    if (host.open(error))
        serve(host, options, false, afterLogon);
    else
        check(false, "the game port's UDP socket", error);

    check(connected.count > 0 && policy.count > 0, "the SDK's shim dispatched the callbacks into the objects registered with it",
        std::to_string(connected.count) + " connected, " + std::to_string(policy.count) + " policy, "
            + std::to_string(connectFailure.count) + " failed attempts, " + std::to_string(disconnected.count) + " disconnected");
}

int steamapi(const Options& options)
{
    // The SDK's shim asks the library for the app id itself, which the engine of a run hands to
    // InitGameServer; SteamAppId is where the library and the SDK's shim both look for it.
    setEnvironment("SteamAppId", std::to_string(options.appId));
    const std::string logPath = prepare(options);

    Sdk sdk;
    std::string error;
    if (!sdk.open(options.sdk, error))
    {
        line("could not go through %s: %s", options.sdk.c_str(), error.c_str());
        return 2;
    }
    line("loaded %s: the SDK's shim of Steamworks %s", options.sdk.c_str(), sdk.flatGeneration() ? "1.58 on" : "1.34");

#ifdef _WIN32
    // The library is loaded in the init, and that is when the registry is hidden.
    HiddenRegistry hiddenRegistry(options.steamNotRunning);
#endif
    const bool started = sdk.init(options.port, options.queryPort, error);
#ifdef _WIN32
    hiddenRegistry.show();
#endif
    if (!started)
    {
        check(false, "the SDK's game server init", error);
        reportAsks(logPath);
        return 2;
    }
    check(true, "the SDK's game server init, with SteamGameServer" + threeDigits(sdk.gameServerNumber()) + " and SteamUtils"
        + threeDigits(sdk.utilsNumber()));

#ifdef _WIN32
    // The SDK's shim loads the library by its own search; which one it got is compared with the
    // one this program loads itself, and another is not asked anything.
    const std::wstring loaded = modulePath(sizeof(void*) == 4 ? L"steamclient.dll" : L"steamclient64.dll");
    std::error_code failure;
    const bool ours = !loaded.empty()
        && std::filesystem::equivalent(std::filesystem::path(loaded), std::filesystem::path(options.library), failure);
    check(ours, "the SDK's shim loaded the library this program loads", std::filesystem::path(loaded).string());
    if (!ours)
    {
        if (!sdk.flatGeneration())
            line("of 1.34 the SDK's shim loads the client the registry names while Steam runs, before a local one; --steam-not-running hides it, as where none runs");
        sdk.shutdown();
        return 2;
    }
#endif
    reportAsks(logPath);

    const int number = sdk.gameServerNumber();
    if (!sdk.flatGeneration() || number <= 12)
        throughSdk<ISteamGameServer011>(sdk, options);
    else if (number == 13)
        throughSdk<ISteamGameServer013>(sdk, options);
    else if (number == 14)
        throughSdk<ISteamGameServer014>(sdk, options);
    else if (number == 15)
        throughSdk<ISteamGameServer>(sdk, options);
    else
        throughSdk<ISteamGameServer016>(sdk, options);

    // What the shutdown of an engine does, done by the SDK's shim.
    sdk.shutdown();
    check(has(logPath, "ReleaseUser: shutting down the game server session"), "the SDK's shutdown ended the session");
    if (has(logPath, "CM server list: asking the Web API"))
    {
        auto until = std::chrono::steady_clock::now() + std::chrono::seconds(60);
        while (!has(logPath, "refreshed from the Web API") && !has(logPath, "the Web API did not answer") && !has(logPath, "TINYSTEAM_CMLIST_OFFLINE")
            && !has(logPath, "CM server list: refresh failed") && std::chrono::steady_clock::now() < until)
            std::this_thread::sleep_for(std::chrono::milliseconds(500));
    }
    if (!logPath.empty())
        reportLog(logPath, options);
    return summary();
}

// ---------------------------------------------------------------------------------------
// probe
// ---------------------------------------------------------------------------------------

int probe(const std::string& addressText, uint16_t port, const std::string& fromText)
{
    uint32_t address = 0;
    uint32_t from = 0;
    if (!parseAddress(addressText, address) || (!fromText.empty() && !parseAddress(fromText, from)))
    {
        line("%s is not an IPv4 address", addressText.c_str());
        return 2;
    }

    UdpSocket socket;
    std::string error;
    if (!socket.bind(from, 0, error))
    {
        line("no socket to ask from: %s", error.c_str());
        return 2;
    }

    const uint32_t source = from == 0 ? primaryAddress() : from;
    line("asking %s:%u from %s", describe(address).c_str(), static_cast<unsigned>(port), describe(source).c_str());
    if ((source >> 24) == 127)
        line("from loopback the library asks for no challenge: the handshake is not seen from here; --from names another address");

    Probe tester(socket, address, port, [] {});
    tester.sequence(nullptr);
    return summary();
}

// ---------------------------------------------------------------------------------------

// A whole number as a word gives it: nothing before or behind the digits, and in range.
template<class Number>
bool parseNumber(const std::string& word, Number& out)
{
    const char* first = word.data();
    const char* const last = first + word.size();
    const auto [end, failure] = std::from_chars(first, last, out);
    return failure == std::errc() && end == last;
}

// What the command line takes, and 2: the code of a run that was not understood.
int usage()
{
    std::printf(
        "tinysteam_lab run [--app 70] [--port 27015] [--interface 2..16] [--client 6..23] [--advertise-seconds 30]\n"
        "                 [--heartbeat 10] [--logon-seconds 90] [--logons 2] [--no-advertise] [--cache]\n"
        "                 [--trace] [--name text] [--dll path]\n"
        "tinysteam_lab probe <ip> <port> [--from <ip>]\n"
        "tinysteam_lab steamapi --sdk <steam_api dll> [--app 70] [--port 27015] [--advertise-seconds 30]\n"
        "                 [--logon-seconds 90] [--no-advertise] [--cache] [--trace] [--name text]\n"
        "                 [--steam-not-running]\n");
    return 2;
}

// What main does, in a form that may throw.
int start(int argc, char** argv)
{
    const std::vector<std::string> words(argv, argv + argc);
    if (words.size() < 2)
        return usage();

    const std::string& mode = words[1];
    Options options;
    options.program = words[0];
    options.library = directoryOf(words[0]) + "/"
        + std::string(
#ifdef _WIN32
            sizeof(void*) == 4 ? "steamclient.dll" : "steamclient64.dll"
#elif defined(__APPLE__)
            "steamclient.dylib"
#else
            "steamclient.so"
#endif
        );

    std::vector<std::string> positional;
    std::string from;
    for (size_t at = 2; at < words.size(); at++)
    {
        const std::string& word = words[at];
        auto value = [&]() -> std::string
        {
            return at + 1 < words.size() ? words[++at] : std::string();
        };
        // The option's number, which is the word after it.
        auto into = [&](auto& out) -> bool
        {
            return parseNumber(value(), out);
        };
        // As into(), with the number raised to least where it is below it.
        auto atLeast = [&](int& out, int least) -> bool
        {
            if (!parseNumber(value(), out))
                return false;
            out = std::max(least, out);
            return true;
        };

        bool taken = true;
        if (word == "--app")
            taken = into(options.appId);
        else if (word == "--port")
            taken = into(options.port);
        else if (word == "--interface")
            taken = into(options.interfaceNumber);
        else if (word == "--client")
            taken = into(options.clientNumber);
        else if (word == "--advertise-seconds")
            taken = atLeast(options.advertiseSeconds, 12);
        else if (word == "--heartbeat")
            taken = atLeast(options.heartbeatSeconds, 1);
        else if (word == "--logon-seconds")
            taken = atLeast(options.logonSeconds, 1);
        else if (word == "--logons")
            taken = atLeast(options.logons, 1);
        else if (word == "--no-advertise")
            options.advertise = false;
        else if (word == "--cache")
            options.cache = true;
        else if (word == "--trace")
            options.trace = true;
        else if (word == "--name")
            options.name = value();
        else if (word == "--dll")
            options.library = value();
        else if (word == "--sdk")
            options.sdk = value();
        else if (word == "--steam-not-running")
            options.steamNotRunning = true;
        else if (word == "--from")
            from = value();
        else if (word == "-h" || word == "--help")
        {
            (void)usage();
            return 0;
        }
        else
            positional.push_back(word);
        if (!taken)
            return usage();
    }

    if (mode == "run")
    {
        if (options.appId == 0 || options.port == 0 || options.interfaceNumber < 2 || options.interfaceNumber > 16
            || options.clientNumber < 6 || options.clientNumber > 23)
            return usage();
        return run(options);
    }

    if (mode == "steamapi")
    {
        if (options.sdk.empty() || options.appId == 0 || options.port == 0)
            return usage();
        return steamapi(options);
    }

    if (mode == "probe" && positional.size() == 2)
    {
        uint16_t port = 0;
        if (!parseNumber(positional[1], port))
            return usage();
        return probe(positional[0], port, from);
    }

    return usage();
}

}    // namespace

int main(int argc, char** argv)
{
    // An exception that came this far has nothing to say its way out with: name it.
    try
    {
        return start(argc, argv);
    }
    catch (const std::exception& e)
    {
        (void)std::fprintf(stderr, "tinysteam_lab: %s\n", e.what());
        return 1;
    }
}
