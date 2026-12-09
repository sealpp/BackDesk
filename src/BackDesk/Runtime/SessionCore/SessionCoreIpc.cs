using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreIpc
{
    internal const int MaxFrameBytes = 8 * 1024 * 1024;

    internal static void ValidatePipeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl) ||
            name.Contains('\\') || name.Contains('/'))
            throw new ArgumentException("Invalid SessionCore pipe name.");
    }

    internal static NamedPipeServerStream CreateServerPipe(string name, SecurityIdentifier user)
    {
        ValidatePipeName(name);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    internal static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancel)
    {
        if (payload.Length is <= 0 or > MaxFrameBytes) throw new InvalidDataException("Invalid SessionCore frame length.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancel).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    internal static async Task<ReadOnlyMemory<byte>> ReadFrameAsync(Stream stream, CancellationToken cancel)
    {
        var header = new byte[4];
        await ReadExactlyAsync(stream, header, cancel).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrameBytes) throw new InvalidDataException("Invalid SessionCore frame length.");
        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, cancel).ConfigureAwait(false);
        return payload;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancel)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[offset..], cancel).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("The SessionCore pipe closed.");
            offset += count;
        }
    }
}
