namespace Restate.Sdk.Generators.Models;

internal sealed class HandlerInfo : IEquatable<HandlerInfo>
{
    public HandlerInfo(
        string name,
        string methodName,
        bool isShared,
        string? inputTypeFullName,
        string? outputTypeFullName,
        string returnTypeFullName,
        string contextParameterType,
        bool hasCancellationToken,
        long? inactivityTimeoutMs = null,
        long? abortTimeoutMs = null,
        long? idempotencyRetentionMs = null,
        long? journalRetentionMs = null,
        bool ingressPrivate = false,
        bool inputCanBeNull = false)
    {
        Name = name;
        MethodName = methodName;
        IsShared = isShared;
        InputTypeFullName = inputTypeFullName;
        OutputTypeFullName = outputTypeFullName;
        ReturnTypeFullName = returnTypeFullName;
        ContextParameterType = contextParameterType;
        HasCancellationToken = hasCancellationToken;
        InactivityTimeoutMs = inactivityTimeoutMs;
        AbortTimeoutMs = abortTimeoutMs;
        IdempotencyRetentionMs = idempotencyRetentionMs;
        JournalRetentionMs = journalRetentionMs;
        IngressPrivate = ingressPrivate;
        InputCanBeNull = inputCanBeNull;
    }

    public string Name { get; }
    public string MethodName { get; }
    public bool IsShared { get; }
    public string? InputTypeFullName { get; }
    public string? OutputTypeFullName { get; }
    public string ReturnTypeFullName { get; }
    public string ContextParameterType { get; }
    public bool HasCancellationToken { get; }
    public long? InactivityTimeoutMs { get; }
    public long? AbortTimeoutMs { get; }
    public long? IdempotencyRetentionMs { get; }
    public long? JournalRetentionMs { get; }
    public bool IngressPrivate { get; }
    public bool InputCanBeNull { get; }

    public bool Equals(HandlerInfo? other)
    {
        if (other is null) return false;
        return Name == other.Name
               && MethodName == other.MethodName
               && IsShared == other.IsShared
               && InputTypeFullName == other.InputTypeFullName
               && OutputTypeFullName == other.OutputTypeFullName
               && ReturnTypeFullName == other.ReturnTypeFullName
               && ContextParameterType == other.ContextParameterType
               && HasCancellationToken == other.HasCancellationToken
               && InactivityTimeoutMs == other.InactivityTimeoutMs
               && AbortTimeoutMs == other.AbortTimeoutMs
               && IdempotencyRetentionMs == other.IdempotencyRetentionMs
               && JournalRetentionMs == other.JournalRetentionMs
               && IngressPrivate == other.IngressPrivate
               && InputCanBeNull == other.InputCanBeNull;
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as HandlerInfo);
    }

    public override int GetHashCode()
    {
#if NETSTANDARD2_0
        unchecked
        {
            var hash = 17;
            hash = hash * 31 + (Name?.GetHashCode() ?? 0);
            hash = hash * 31 + (MethodName?.GetHashCode() ?? 0);
            hash = hash * 31 + IsShared.GetHashCode();
            hash = hash * 31 + (InputTypeFullName?.GetHashCode() ?? 0);
            hash = hash * 31 + (OutputTypeFullName?.GetHashCode() ?? 0);
            hash = hash * 31 + (ReturnTypeFullName?.GetHashCode() ?? 0);
            hash = hash * 31 + (ContextParameterType?.GetHashCode() ?? 0);
            hash = hash * 31 + HasCancellationToken.GetHashCode();
            hash = hash * 31 + (InactivityTimeoutMs?.GetHashCode() ?? 0);
            hash = hash * 31 + (AbortTimeoutMs?.GetHashCode() ?? 0);
            hash = hash * 31 + (IdempotencyRetentionMs?.GetHashCode() ?? 0);
            hash = hash * 31 + (JournalRetentionMs?.GetHashCode() ?? 0);
            hash = hash * 31 + IngressPrivate.GetHashCode();
            hash = hash * 31 + InputCanBeNull.GetHashCode();
            return hash;
        }
#else
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(MethodName);
        hash.Add(IsShared);
        hash.Add(InputTypeFullName);
        hash.Add(OutputTypeFullName);
        hash.Add(ReturnTypeFullName);
        hash.Add(ContextParameterType);
        hash.Add(HasCancellationToken);
        hash.Add(InactivityTimeoutMs);
        hash.Add(AbortTimeoutMs);
        hash.Add(IdempotencyRetentionMs);
        hash.Add(JournalRetentionMs);
        hash.Add(IngressPrivate);
        hash.Add(InputCanBeNull);
        return hash.ToHashCode();
#endif
    }
}
