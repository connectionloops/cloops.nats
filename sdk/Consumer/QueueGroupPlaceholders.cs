using System.Net;
using System.Text.RegularExpressions;

namespace CLOOPS.NATS;

/// <summary>Expands the runtime placeholders allowed in a queue group name.</summary>
internal static class QueueGroupPlaceholders
{
    /// <summary>
    /// Resolves placeholders in queue group names to support runtime values.
    /// Supported placeholders:
    /// - {POD_NAME} - resolves to POD_NAME env var, or HOSTNAME, or machine name
    /// - {HOSTNAME} - resolves to HOSTNAME env var, or machine name
    /// - {MACHINE_NAME} - resolves to machine name
    /// - {ENV:VAR_NAME} - resolves to any environment variable
    /// </summary>
    internal static string Resolve(string queueGroupName)
    {
        if (string.IsNullOrEmpty(queueGroupName))
            return queueGroupName;

        string resolved = queueGroupName;

        // Resolve {POD_NAME} - try POD_NAME env var first, then HOSTNAME, then machine name
        if (resolved.Contains("{POD_NAME}"))
        {
            var podName = Environment.GetEnvironmentVariable("POD_NAME")
                ?? Environment.GetEnvironmentVariable("HOSTNAME")
                ?? Dns.GetHostName();
            resolved = resolved.Replace("{POD_NAME}", podName);
        }

        // Resolve {HOSTNAME} - try HOSTNAME env var first, then machine name
        if (resolved.Contains("{HOSTNAME}"))
        {
            var hostname = Environment.GetEnvironmentVariable("HOSTNAME")
                ?? Dns.GetHostName();
            resolved = resolved.Replace("{HOSTNAME}", hostname);
        }

        // Resolve {MACHINE_NAME} - use machine name
        if (resolved.Contains("{MACHINE_NAME}"))
        {
            var machineName = Dns.GetHostName();
            resolved = resolved.Replace("{MACHINE_NAME}", machineName);
        }

        // Resolve {ENV:VAR_NAME} pattern
        var envVarPattern = Regex.Match(resolved, @"\{ENV:([^}]+)\}");
        while (envVarPattern.Success)
        {
            var envVarName = envVarPattern.Groups[1].Value;
            var envVarValue = Environment.GetEnvironmentVariable(envVarName) ?? "";
            resolved = resolved.Replace($"{{ENV:{envVarName}}}", envVarValue);
            envVarPattern = envVarPattern.NextMatch();
        }

        return resolved;
    }
}
