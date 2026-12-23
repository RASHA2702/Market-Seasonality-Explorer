namespace FiatCryptoGateway.Application;

/// <summary>
/// Where a row stands in a list that comes newest first (and, among rows made at the same moment, by identifier, the highest first). The
/// next part of the list starts after the last row shown, so a row added meanwhile neither repeats one nor hides one.
/// </summary>
public sealed record ListPosition(DateTimeOffset CreatedAt, Guid Id)
{
    /// <summary>Whether the row <paramref name="id"/>, made at <paramref name="createdAt"/>, comes later in the list than this one.</summary>
    public bool IsFollowedBy(DateTimeOffset createdAt, Guid id) => createdAt < CreatedAt || (createdAt == CreatedAt && id.CompareTo(Id) < 0);
}
