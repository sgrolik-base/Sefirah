using Sefirah.Utils;

namespace Sefirah.Services;

public sealed partial record ExternalActivation(string Id, ExternalLink? Link, bool IsRejection);

public sealed class PendingExternalActivation
{
    private ExternalActivation? pending;
    public void Replace(ExternalLink? value, bool isRejection)
        => pending = value is null && !isRejection ? null : new(Guid.NewGuid().ToString(), value, isRejection);
    public ExternalActivation? Take()
    {
        var result = pending;
        pending = null;
        return result;
    }
}
