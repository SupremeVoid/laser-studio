namespace LaserStudio.Core.Transport;

/// <summary>
/// Byte-level link to a GRBL controller. Implementations deliver complete text lines
/// (without CR/LF) on a background thread and must be safe to <see cref="Write"/> from any thread.
/// </summary>
public interface ITransport : IDisposable
{
    string Name { get; }
    bool IsOpen { get; }
    void Open();
    void Close();
    void Write(ReadOnlySpan<byte> data);
    event Action<string>? LineReceived;
    /// <summary>Raised once when the link dies unexpectedly (cable pulled, device powered off).</summary>
    event Action<Exception>? Faulted;
}
