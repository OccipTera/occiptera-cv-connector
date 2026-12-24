namespace OccipLab.Connector.Cli;

/// <summary>
/// The arguments of one command, split into the positional words and the <c>--name value</c> options. A command that finds an
/// option it does not know throws <see cref="UsageException"/> through <see cref="Require"/>/the option getters, so a typo is a
/// usage error, not a silent default.
/// </summary>
public sealed class ParsedArgs
{
    public ParsedArgs(IReadOnlyList<string> positional, IReadOnlyDictionary<string, string> options)
    {
        Positional = positional;
        _options = new Dictionary<string, string>(options, StringComparer.Ordinal);
    }

    private readonly Dictionary<string, string> _options;

    public IReadOnlyList<string> Positional { get; }

    public static ParsedArgs Parse(string[] args)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
                continue;
            }

            var body = arg[2..];
            var name = body;
            string? value = null;
            var equals = body.IndexOf('=');
            if (equals >= 0)
            {
                name = body[..equals];
                value = body[(equals + 1)..];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }

            if (name.Length == 0)
            {
                throw new UsageException("an option is missing its name");
            }

            options[name] = value ?? string.Empty;
        }

        return new ParsedArgs(positional, options);
    }

    public bool Has(string name) => _options.ContainsKey(name);

    /// <summary>The option's value, or a usage error naming it.</summary>
    public string Require(string name) =>
        _options.TryGetValue(name, out var value)
            ? value
            : throw new UsageException($"the option --{name} needs a value");

    public string? Get(string name) => _options.TryGetValue(name, out var value) ? value : null;

    /// <summary>Every option the command was given, so a command can refuse the ones it does not know.</summary>
    public IReadOnlyCollection<string> OptionNames => _options.Keys;
}
