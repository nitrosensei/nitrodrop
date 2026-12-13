// Nitro.Continuity.Linux: libc entry points for Bluetooth sockets (socket/connect/poll/recv/send/close/getsockopt).
// Copyright (c) 2026 Nitrobyte.

using System.Runtime.InteropServices;

namespace Nitro.Continuity.Linux.Native;

/// <summary>
/// Thin glibc imports (LibraryImport = source-generated marshalling, NativeAOT-safe). Linux-only: every caller is reached
/// through <see cref="OperatingSystem.IsLinux"/> checks in the public types.
/// </summary>
internal static unsafe partial class LibC
{
    private const string Lib = "libc";

    public const int AF_BLUETOOTH = 31;
    public const int SOCK_STREAM = 1;
    public const int SOCK_SEQPACKET = 5;
    public const int SOCK_CLOEXEC = 0x80000;
    public const int BTPROTO_L2CAP = 0;
    public const int BTPROTO_RFCOMM = 3;

    public const int SOL_SOCKET = 1;
    public const int SO_TYPE = 3;
    public const int SOL_BLUETOOTH = 274;
    public const int BT_SECURITY = 4;
    public const byte BT_SECURITY_LOW = 1;
    public const byte BT_SECURITY_MEDIUM = 2;

    public const int SHUT_RDWR = 2;
    public const short POLLIN = 0x001;
    public const int MSG_NOSIGNAL = 0x4000;

    public const int EINTR = 4;
    public const int EAGAIN = 11;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport(Lib, EntryPoint = "socket", SetLastError = true)]
    public static partial int Socket(int domain, int type, int protocol);

    [LibraryImport(Lib, EntryPoint = "connect", SetLastError = true)]
    public static partial int Connect(int fd, byte* addr, int addrLen);

    [LibraryImport(Lib, EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport(Lib, EntryPoint = "shutdown", SetLastError = true)]
    public static partial int Shutdown(int fd, int how);

    [LibraryImport(Lib, EntryPoint = "recv", SetLastError = true)]
    public static partial nint Recv(int fd, byte* buf, nint len, int flags);

    [LibraryImport(Lib, EntryPoint = "send", SetLastError = true)]
    public static partial nint Send(int fd, byte* buf, nint len, int flags);

    [LibraryImport(Lib, EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(PollFd* fds, nuint nfds, int timeoutMs);

    [LibraryImport(Lib, EntryPoint = "getsockopt", SetLastError = true)]
    public static partial int GetSockOpt(int fd, int level, int name, void* value, int* len);

    [LibraryImport(Lib, EntryPoint = "setsockopt", SetLastError = true)]
    public static partial int SetSockOpt(int fd, int level, int name, void* value, int len);

    [LibraryImport(Lib, EntryPoint = "strerror")]
    private static partial nint StrError(int errno);

    public static string ErrorText(int errno)
    {
        var p = StrError(errno);
        return p == 0 ? $"errno {errno}" : $"{Marshal.PtrToStringUTF8(p)} (errno {errno})";
    }
}
