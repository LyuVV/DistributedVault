namespace DistributedVault.Core;

/// <summary>Total order used to resolve concurrent writes from different nodes.</summary>
public readonly record struct CommitId(long Clock, string NodeId) : IComparable<CommitId>
{
    public int CompareTo(CommitId other)
    {
        var byClock = Clock.CompareTo(other.Clock);
        return byClock != 0 ? byClock : string.CompareOrdinal(NodeId, other.NodeId);
    }

    public static bool TryParse(string value, out CommitId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var separator = value.IndexOf('-');
        if (separator <= 0 || !long.TryParse(value.AsSpan(0, separator), out var clock))
            return false;

        try
        {
            id = new CommitId(clock, Base64Url.Decode(value[(separator + 1)..]));
            return id.NodeId.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public string ToKeyPart() => $"{Clock:D12}-{Base64Url.Encode(NodeId)}";

    public static int Compare(string left, string right)
    {
        var parsedLeft = TryParse(left, out var a);
        var parsedRight = TryParse(right, out var b);
        return parsedLeft && parsedRight ? a.CompareTo(b) : string.CompareOrdinal(left, right);
    }

    public override string ToString() => ToKeyPart();
}
