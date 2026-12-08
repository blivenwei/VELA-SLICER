namespace Vela.Application;

/// <summary>UI language forwarded to kernel Workers. The host sets it; new Workers receive it at launch, live Workers get
/// "set-language".</summary>
public static class KernelLanguage
{
    private static string? current;
    public static string? Current => Volatile.Read(ref current);
    public static event Action<string>? Changed;
    public static void Set(string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        if (Interlocked.Exchange(ref current, language) == language) return;
        Changed?.Invoke(language);
    }
}
