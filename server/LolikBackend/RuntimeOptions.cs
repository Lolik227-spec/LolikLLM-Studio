namespace LolikBackend;

/// <summary>
/// Startup-only switches. <c>--test-mode</c> (or <c>LOLIK_TEST_MODE=1</c>) keeps the backend
/// fully functional on the control API while never spawning llama-server and never querying
/// the GPU, so smoke tests can run on a machine whose model is still downloading.
/// </summary>
public sealed class RuntimeOptions
{
    public RuntimeOptions(string[] args)
    {
        args ??= Array.Empty<string>();

        TestMode = args.Any(a => a.Equals("--test-mode", StringComparison.OrdinalIgnoreCase))
                   || IsTruthy(Environment.GetEnvironmentVariable("LOLIK_TEST_MODE"));

        ControlPort = ParsePort(args, "--control-port")
                      ?? ParsePortEnv("LOLIK_CONTROL_PORT");
    }

    public bool TestMode { get; }

    /// <summary>Optional override for the control listener port (loopback only).</summary>
    public int? ControlPort { get; }

    private static int? ParsePort(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length &&
                int.TryParse(args[i + 1], out var value))
                return value is >= 1 and <= 65535 ? value : null;

            var prefix = name + "=";
            if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i][prefix.Length..], out var inline))
                return inline is >= 1 and <= 65535 ? inline : null;
        }

        return null;
    }

    private static int? ParsePortEnv(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) && value is >= 1 and <= 65535 ? value : null;
    }

    private static bool IsTruthy(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.Ordinal) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase));
}
