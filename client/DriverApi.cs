using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal enum ReadDriverOperation : ulong
{
    Copy = 0,
    Read = 1,
    Scan = 2,
    Protect = 3,
    Patch = 4,
    WriteInteger = 5,
    BatchRead = 6,
    ReadWithProtect = 7,
    ReadHex = 8,
    Unload = 9,
    FreezeWrite = 10,
    Unfreeze = 11
}

internal static class ReadDriverFlags
{
    public const ulong Silent = 0x0000000000000001UL;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ReadDriverRequest
{
    // This struct mirrors common/protocol.h and must remain layout-compatible with the native request.
    public ulong SourceProcessId;
    public ulong SourceAddress;
    public ulong TargetProcessId;
    public ulong TargetAddress;
    public ulong Size;
    public ulong Operation;
    public ulong Flags;
    public ulong Reserved2;
    public ulong Reserved3;
    public ulong Reserved4;
    public ulong Reserved5;

    internal byte[] GetResponseBytes(int count)
    {
        if (count <= 0)
        {
            return Array.Empty<byte>();
        }

        int responseSize = Marshal.SizeOf<ReadDriverRequest>();
        int copyLength = Math.Min(count, responseSize);
        Span<byte> bytes = stackalloc byte[responseSize];
        ReadDriverRequest value = this;

        MemoryMarshal.Write(bytes, in value);
        return bytes[..copyLength].ToArray();
    }

    internal ulong GetResponseAddress()
    {
        return SourceProcessId;
    }

    internal string GetResponseString(int count)
    {
        if (count <= 0)
            return string.Empty;
        var bytes = GetResponseBytes(count);
        int end = bytes.Length;
        while (end > 0 && bytes[end - 1] == 0)
            end--;
        return System.Text.Encoding.ASCII.GetString(bytes, 0, end);
    }
}

internal static class DriverApi
{
   private const string DeviceName = @"\\.\Global\Ki000";

    private const uint FileDeviceUnknown = 0x00000022;
    private const uint ReadDriverIoctlCode = 0x0701;
    private const uint MethodBuffered = 0;
    private const uint FileSpecialAccess = 0;
    private const uint ReadDriverIoctlRequest =
        (FileDeviceUnknown << 16) | (FileSpecialAccess << 14) | (ReadDriverIoctlCode << 2) | MethodBuffered;

    // Mirrors READDRIVER_MAX_SCAN_SIZE in common/protocol.h (256 MiB).
    private const ulong MaxScanSize = 256UL * 1024 * 1024;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    internal static bool TryParseUlong(string input, out ulong value)
    {
        if (input.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(input.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        return ulong.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    internal static bool SendDriverRequest(ReadDriverRequest request, out ReadDriverRequest response, out uint bytesReturned, out string? error)
    {
        bytesReturned = 0;
        error = null;
        response = default;

        using SafeFileHandle handle = CreateFileW(
            DeviceName,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            error = $"CreateFileW failed with error {Marshal.GetLastWin32Error()}";
            return false;
        }

        bool ok = DeviceIoControl(
            handle,
            ReadDriverIoctlRequest,
            ref request,
            (uint)Marshal.SizeOf<ReadDriverRequest>(),
            out ReadDriverRequest outBuffer,
            (uint)Marshal.SizeOf<ReadDriverRequest>(),
            out uint lpBytesReturned,
            IntPtr.Zero);

        if (!ok)
        {
            error = $"DeviceIoControl failed with error {Marshal.GetLastWin32Error()}";
            return false;
        }

        response = outBuffer;
        bytesReturned = lpBytesReturned;
        return true;
    }

    internal static byte[] ReadProcess(ulong pid, ulong address, ulong size)
    {
        var request = new ReadDriverRequest
        {
            SourceProcessId = pid,
            SourceAddress = address,
            Size = size,
            Operation = (ulong)ReadDriverOperation.Read,
            Flags = ReadDriverFlags.Silent
        };

        if (SendDriverRequest(request, out var resp, out var bytesReturned, out _))
        {
            return resp.GetResponseBytes((int)bytesReturned);
        }
        return Array.Empty<byte>();
    }

    internal static ulong ScanProcess(ulong pid, ulong startAddress, ulong scanSize, byte[] pattern, out string? error)
    {
        error = null;

        if (pattern.Length == 0 || pattern.Length > 8)
        {
            error = "scan pattern must contain 1-8 bytes";
            return 0;
        }

        if (scanSize == 0 || scanSize > MaxScanSize)
        {
            error = $"scan size must be between 1 and {MaxScanSize} bytes";
            return 0;
        }

        var request = new ReadDriverRequest
        {
            SourceProcessId = pid,
            SourceAddress = startAddress,
            TargetProcessId = scanSize,
            Size = (ulong)pattern.Length,
            Operation = (ulong)ReadDriverOperation.Scan,
            Flags = ReadDriverFlags.Silent
        };

        request.TargetAddress = pattern[0];
        for (int i = 1; i < pattern.Length; i++)
        {
            request.TargetAddress |= ((ulong)pattern[i]) << (i * 8);
        }

        if (!SendDriverRequest(request, out var resp, out var bytesReturned, out error))
        {
            return 0;
        }

        if (bytesReturned >= sizeof(ulong))
        {
            return resp.GetResponseAddress();
        }
        return 0;
    }

    internal static string ReadHex(ulong pid, ulong address, ulong size)
    {
        var request = new ReadDriverRequest
        {
            SourceProcessId = pid,
            SourceAddress = address,
            Size = size,
            Operation = (ulong)ReadDriverOperation.ReadHex,
            Flags = ReadDriverFlags.Silent
        };

        if (SendDriverRequest(request, out var resp, out var bytesReturned, out _))
        {
            return resp.GetResponseString((int)bytesReturned);
        }
        return string.Empty;
    }

    internal static bool UnloadDriver(out string? error)
    {
        error = null;

        var request = new ReadDriverRequest
        {
            Operation = (ulong)ReadDriverOperation.Unload,
            Flags = ReadDriverFlags.Silent
        };

        if (!SendDriverRequest(request, out _, out _, out error))
        {
            return false;
        }

        return true;
    }

    internal static bool TryCreateFreezeRequest(
        ulong pid,
        ulong value,
        IReadOnlyList<ulong>? addresses,
        ulong size,
        out ReadDriverRequest request,
        out string? error)
    {
        request = default;
        error = null;

        if (pid == 0)
        {
            error = "process ID must be greater than zero";
            return false;
        }

        if (size is not (1 or 2 or 4 or 8))
        {
            error = "size must be 1, 2, 4, or 8 bytes";
            return false;
        }

        ulong maximumValue = size == 8
            ? ulong.MaxValue
            : (1UL << (int)(size * 8)) - 1;
        if (value > maximumValue)
        {
            error = $"value {value} does not fit in {size} byte(s)";
            return false;
        }

        if (addresses == null || addresses.Count == 0 || addresses.Count > 4)
        {
            error = "addresses must contain 1-4 entries";
            return false;
        }

        var uniqueAddresses = new HashSet<ulong>();
        for (int i = 0; i < addresses.Count; i++)
        {
            if (addresses[i] == 0)
            {
                error = $"address {i + 1} must be greater than zero";
                return false;
            }

            if (!uniqueAddresses.Add(addresses[i]))
            {
                error = $"address {i + 1} duplicates an earlier address";
                return false;
            }
        }

        request = new ReadDriverRequest
        {
            SourceProcessId = pid,
            SourceAddress = value,
            TargetAddress = addresses[0],
            Operation = (ulong)ReadDriverOperation.FreezeWrite,
            Size = size,
            Flags = ReadDriverFlags.Silent
        };

        if (addresses.Count > 1)
            request.TargetProcessId = addresses[1];
        if (addresses.Count > 2)
            request.Reserved2 = addresses[2];
        if (addresses.Count > 3)
            request.Reserved3 = addresses[3];

        return true;
    }

    internal static bool FreezeWrite(ulong pid, ulong value, ulong[] addresses, ulong size, out string? error)
    {
        if (!TryCreateFreezeRequest(pid, value, addresses, size, out ReadDriverRequest request, out error))
        {
            return false;
        }

        return SendDriverRequest(request, out _, out _, out error);
    }

    internal static ReadDriverRequest CreateUnfreezeRequest(ulong pid, ulong address)
    {
        return new ReadDriverRequest
        {
            SourceProcessId = pid,
            SourceAddress = address,
            Operation = (ulong)ReadDriverOperation.Unfreeze,
            Flags = ReadDriverFlags.Silent
        };
    }

    internal static bool Unfreeze(ulong pid, ulong address, out string? error)
    {
        error = null;
        ReadDriverRequest request = CreateUnfreezeRequest(pid, address);
        return SendDriverRequest(request, out _, out _, out error);
    }

    internal static bool Unfreeze(ulong address, out string? error)
    {
        return Unfreeze(0, address, out error);
    }

    internal static bool UnfreezeAll(ulong pid, out string? error)
    {
        return Unfreeze(pid, 0, out error);
    }

    internal static bool UnfreezeAll(out string? error)
    {
        return UnfreezeAll(0, out error);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref ReadDriverRequest lpInBuffer,
        uint nInBufferSize,
        out ReadDriverRequest lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
