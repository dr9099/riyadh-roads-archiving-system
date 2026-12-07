namespace Riyadh.Archive.Core;

public sealed record SessionLease(Guid UserId, Guid DeviceId, AccountRole Role, DateTimeOffset VerifiedUtc, DateTimeOffset ExpiresUtc);

public sealed class AccessPolicy(SessionLease lease, TimeProvider? clock = null)
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    DateTimeOffset _highestUtc=lease.VerifiedUtc;
    long _startTimestamp=(clock??TimeProvider.System).GetTimestamp();
    TimeSpan _budget=lease.ExpiresUtc-(clock??TimeProvider.System).GetUtcNow();
    public SessionLease Lease { get; private set; } = lease;
    public bool CanWrite
    {
        get
        {
            var now=_clock.GetUtcNow();
            if(now<_highestUtc.AddSeconds(-30))_budget=TimeSpan.Zero;
            if(now>_highestUtc)_highestUtc=now;
            return Lease.Role==AccountRole.Employee && now<Lease.ExpiresUtc && _clock.GetElapsedTime(_startTimestamp)<_budget;
        }
    }
    public bool CanReadContent => Lease.Role == AccountRole.Employee;
    public void RequireWrite()
    {
        if (!CanWrite) throw new UnauthorizedAccessException("انتهت مهلة العمل دون اتصال. الأعمال محفوظة ويمكن عرضها؛ اتصل بالسيرفر لمتابعة العمل.");
    }
    public void RequireUser(Guid userId)
    {
        if (userId != Lease.UserId || !CanReadContent) throw new UnauthorizedAccessException("لا تملك صلاحية الوصول إلى محتوى هذا المستند.");
    }
    public void Renew(SessionLease validatedLease)
    {
        if (validatedLease.UserId != Lease.UserId || validatedLease.DeviceId != Lease.DeviceId)
            throw new UnauthorizedAccessException("تصريح الجهاز غير مطابق.");
        Lease = validatedLease;
        _highestUtc=_clock.GetUtcNow();_startTimestamp=_clock.GetTimestamp();_budget=validatedLease.ExpiresUtc-_highestUtc;
    }
}

public sealed record DocumentMetadata(Guid Id, Guid UserId, DocumentKind Kind, string Title, string Number,
    string Project, string Network, string Counterparty, DocumentState State, DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc, int Revision, decimal? TotalAmount, decimal? TotalQuantity);

public static class MetadataProjection
{
    public static DocumentMetadata From(ArchiveDocument d) => new(d.Id, d.UserId, d.Kind, d.Title, d.Number,
        d.Project, d.Network, d.Supplier, d.State, d.CreatedUtc, d.UpdatedUtc, d.Revision,
        ArchiveRules.Calculate(d).Total, d.Lines.Any(x => x.Received.HasValue) ? d.Lines.Sum(x => x.Received ?? 0) : null);
}
