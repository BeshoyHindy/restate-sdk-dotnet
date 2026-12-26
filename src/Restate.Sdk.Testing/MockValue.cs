namespace Restate.Sdk.Testing;

/// <summary>Reads a value that a test has prepared or a handler has stored.</summary>
internal static class MockValue
{
    /// <summary>
    ///     Returns the value as <typeparamref name="T" />. A mock does not turn values into JSON, so the
    ///     type must fit. If it does not, the message starts with <paramref name="origin" /> and names both.
    /// </summary>
    public static T Read<T>(object? value, string origin)
    {
        try
        {
            return (T)value!;
        }
        catch (Exception ex) when (ex is InvalidCastException or NullReferenceException)
        {
            throw new InvalidCastException(
                $"{origin} as {value?.GetType().ToString() ?? "null"}, but is read as {typeof(T)}. Use the same type.",
                ex);
        }
    }
}
