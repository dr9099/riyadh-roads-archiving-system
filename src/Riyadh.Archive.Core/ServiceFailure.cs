namespace Riyadh.Archive.Core;

public sealed record ServiceFailure(string? Error, string? Trace = null)
{
    public string UserMessage(string fallback)
    {
        var message = !string.IsNullOrWhiteSpace(Error) && Error.Length <= 2000 ? Error : fallback;
        // Only our generated opaque identifier may be echoed, never an arbitrary route or value.
        return Guid.TryParseExact(Trace, "N", out var reference)
            ? message + "\nمعرّف التتبع للدعم: " + reference.ToString("N")
            : message;
    }
}
