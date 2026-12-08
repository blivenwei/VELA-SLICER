using System.Reflection;
using System.Text;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>A command. The id is <c>group.name</c>; the name defaults to the method name in snake_case. The method is static, takes a
/// <see cref="CliContext"/> and returns <c>Task&lt;CliReply&gt;</c>.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class CliCommandAttribute(string group) : Attribute
{
    public string Group { get; } = group;
    public string? Name { get; init; }
    public string Description { get; init; } = "";
    public string[] Tags { get; init; } = [];
}

/// <summary>An argument. Positional ones are filled from the bare words in declaration order; every argument may also be
/// given as <c>--name value</c>. A flag is given as <c>--name</c> alone.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class CliArgAttribute(string name, string description) : Attribute
{
    public string Name { get; } = name;
    public string Description { get; } = description;
    public bool Required { get; init; }
    public bool Positional { get; init; }
    public bool Flag { get; init; }
}

internal sealed record CliCommandInfo(string Id, string Group, string Name, string Description, string[] Tags, CliArgAttribute[] Args,
    Func<CliContext, Task<CliReply>> Run)
{
    public bool Is(string tag) => Tags.Contains(tag, StringComparer.Ordinal);
}

internal static class CliRegistry
{
    private static readonly Lazy<IReadOnlyDictionary<string, CliCommandInfo>> commands = new(Discover);
    public static IReadOnlyDictionary<string, CliCommandInfo> All => commands.Value;

    private static IReadOnlyDictionary<string, CliCommandInfo> Discover()
    {
        var found = new SortedDictionary<string, CliCommandInfo>(StringComparer.Ordinal);
        foreach (var type in typeof(CliRegistry).Assembly.GetTypes())
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.GetCustomAttribute<CliCommandAttribute>() is not { } command) continue;
                if (method.ReturnType != typeof(Task<CliReply>) || method.GetParameters() is not [{ ParameterType: var p }] || p != typeof(CliContext))
                    throw new InvalidOperationException("CLI command " + type.Name + "." + method.Name + " must be static Task<CliReply>(CliContext).");
                var name = command.Name ?? SnakeCase(method.Name);
                var id = command.Group + "." + name;
                var run = method.CreateDelegate<Func<CliContext, Task<CliReply>>>();
                if (!found.TryAdd(id, new(id, command.Group, name, command.Description, command.Tags,
                        method.GetCustomAttributes<CliArgAttribute>().ToArray(), run)))
                    throw new InvalidOperationException("Duplicate CLI command " + id + ".");
            }
        return found;
    }

    internal static string SnakeCase(string name)
    {
        var text = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0) text.Append('_');
            text.Append(char.ToLowerInvariant(name[i]));
        }
        return text.ToString();
    }
}
