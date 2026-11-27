namespace DistributedVault.Core;

/// <summary>Opaque key of an immutable object inside a provider.</summary>
public readonly record struct ObjectKey(string Value)
{
    public static ObjectKey From(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return new ObjectKey(value);
    }

    public static implicit operator ObjectKey(string value) => From(value);

    public override string ToString() => Value;
}

public readonly record struct ObjectPrefix(string Value)
{
    public static ObjectPrefix From(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return new ObjectPrefix(value);
    }

    public override string ToString() => Value;
}

public sealed record StoredObjectInfo(ObjectKey Key, long? Size, DateTimeOffset? LastModified);
