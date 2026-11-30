namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// An <see cref="IProgress{T}"/> that reports on the calling thread.
/// </summary>
/// <remarks>
/// <see cref="Progress{T}"/> posts every report to the thread pool when there
/// is no UI context, so reports can arrive out of order and a transfer can
/// look like it went backwards. The queue reads these values on its own
/// timer, so reporting in place is both cheaper and correct.
/// </remarks>
public sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
