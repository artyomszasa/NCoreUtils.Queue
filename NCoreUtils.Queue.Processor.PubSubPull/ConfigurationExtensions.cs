using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;

namespace NCoreUtils.Queue;

internal static class ConfigurationExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string GetRequiredValue(this IConfiguration configuration, string path)
    {
        var value = configuration[path];
        if (value is null)
        {
            var fullPath = configuration is IConfigurationSection section
                ? $"{section.Path}:{path}"
                : path;
            throw new InvalidOperationException($"No configuration value found at \"{fullPath}\".");
        }
        return value;
    }
}