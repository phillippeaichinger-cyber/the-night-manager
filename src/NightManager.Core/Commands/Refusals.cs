namespace NightManager.Core.Commands;

/// <summary>
/// An expected "no" to a remote command (the roof rule, a tick that is off, a device not connected) is thrown by the
/// plugin's own code as a plain <see cref="InvalidOperationException"/> with the words for the phone. It is logged as
/// one warning line. Anything else (another type, or one thrown inside .NET or NINA) is a real failure, logged in full.
/// </summary>
public static class Refusals {
    public static bool IsRefusal(Exception exception) =>
        exception.GetType() == typeof(InvalidOperationException)
        && exception.InnerException is null
        && exception.TargetSite?.DeclaringType?.Assembly.GetName().Name is { } thrower
        && thrower.StartsWith("NightManager", StringComparison.Ordinal);
}
