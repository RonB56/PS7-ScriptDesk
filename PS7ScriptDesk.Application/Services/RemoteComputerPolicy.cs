using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Services;

public static class RemoteComputerPolicy
{
    public static IReadOnlyList<string> WinRmAuthenticationMethods { get; } = Array.AsReadOnly(new[]
    {
        "Default", "Basic", "Negotiate", "NegotiateWithImplicitCredential", "Credssp", "Digest", "Kerberos"
    });

    public static string NormalizeAddress(string address)
    {
        var value = (address ?? "").Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
            value = value[1..^1];
        if (value.Contains('%') || value.Length is 0 or > 253)
            throw new ArgumentException("Enter a valid hostname or IP address.");
        if (value.Contains(':'))
        {
            if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ArgumentException("Enter a valid IPv6 address.");
            return ip.ToString().ToLowerInvariant();
        }
        if (value.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            var parts = value.Split('.');
            if (parts.Length != 4 || parts.Any(p => p.Length == 0 || p.Length > 3 ||
                (p.Length > 1 && p[0] == '0') || !byte.TryParse(p, out _)) ||
                !IPAddress.TryParse(value, out var ip))
                throw new ArgumentException("Enter a valid dotted IPv4 address.");
            return ip.ToString();
        }
        if (value.Split('.').Any(label => !Regex.IsMatch(label, @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$",
                RegexOptions.CultureInvariant)))
            throw new ArgumentException("Enter a valid hostname or IP address.");
        return value.ToLowerInvariant();
    }

    public static RemoteComputer Validate(RemoteComputer computer)
    {
        var address = (computer.Address ?? "").Trim();
        var normalized = NormalizeAddress(address);
        var name = (computer.Username ?? "").Trim();
        var nickname = (computer.Nickname ?? "").Trim();
        if (nickname.Length is 0 or > 100 || nickname.Any(char.IsControl))
            throw new ArgumentException("Enter a nickname of up to 100 characters.");
        if (!Enum.IsDefined(computer.Method))
            throw new ArgumentException("Choose a supported connection method.");
        if (computer.Method == RemoteConnectionMethod.Ssh &&
            !Regex.IsMatch(name, @"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Enter a valid SSH username.");
        var configuration = (computer.ConfigurationName ?? "").Trim();
        if (computer.Method == RemoteConnectionMethod.WinRm &&
            !Regex.IsMatch(configuration, @"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Enter a registered PowerShell endpoint name.");
        if (computer.Method == RemoteConnectionMethod.WinRm && computer.WinRmAuthentication is { } authentication &&
            !WinRmAuthenticationMethods.Contains(authentication))
            throw new ArgumentException("Choose a supported WinRM authentication method.");
        if (computer.Port is < 1 or > 65535)
            throw new ArgumentException("Port must be between 1 and 65535.");
        var key = computer.Method != RemoteConnectionMethod.Ssh || string.IsNullOrWhiteSpace(computer.KeyFilePath)
            ? null : computer.KeyFilePath.Trim();
        if (key is not null && (key.Any(c => char.IsControl(c) || (c >= (char)0x2018 && c <= (char)0x201B)) || !Path.IsPathFullyQualified(key)))
            throw new ArgumentException("Choose an existing absolute private key path.");
        var subsystem = computer.Method != RemoteConnectionMethod.Ssh || string.IsNullOrWhiteSpace(computer.SshSubsystem)
            ? null : computer.SshSubsystem.Trim();
        if (subsystem is { } sshSubsystem && (sshSubsystem.Length > 128 ||
            !Regex.IsMatch(sshSubsystem, @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Enter a valid SSH PowerShell subsystem name.");
        if (string.Equals(subsystem, "powershell", StringComparison.Ordinal)) subsystem = null;
        return computer with { Id = computer.Id == Guid.Empty ? Guid.NewGuid() : computer.Id,
            Address = address, NormalizedAddress = normalized, Username = name, Nickname = nickname,
            KeyFilePath = key, SshSubsystem = subsystem, ConfigurationName = configuration };
    }

    public static string ConnectCommand(RemoteComputer computer)
    {
        var c = Validate(computer);
        static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        if (c.Method == RemoteConnectionMethod.WinRm)
        {
            if (c.WinRmAuthentication is null)
                throw new ArgumentException("Select the WinRM authentication method before connecting.");
            var command = "Enter-PSSession -ComputerName " + Literal(c.NormalizedAddress)
                + " -Port " + c.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " -ConfigurationName " + Literal(c.ConfigurationName) + " -Authentication " + c.WinRmAuthentication
                + (c.UseSsl ? " -UseSSL" : "");
            if (!c.UseExplicitCredential) return command;
            // Cancellation must never fall back to the current Windows identity.
            var variable = "__ps7sdCredential" + Guid.NewGuid().ToString("N");
            return "try { $" + variable + " = Get-Credential -ErrorAction Stop; " +
                "if ($null -ne $" + variable + ") { " + command + " -Credential $" + variable + " } " +
                "} finally { Remove-Variable " + variable + " -ErrorAction SilentlyContinue }";
        }
        return "Enter-PSSession -HostName " + Literal(c.NormalizedAddress) + " -UserName " + Literal(c.Username)
            + " -Port " + c.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (c.KeyFilePath is null ? "" : " -KeyFilePath " + Literal(c.KeyFilePath))
            + (c.SshSubsystem is null ? "" : " -Subsystem " + Literal(c.SshSubsystem));
    }

    public static bool SameEndpoint(RemoteComputer a, RemoteComputer b) =>
        a.NormalizedAddress == b.NormalizedAddress && a.Method == b.Method && a.Port == b.Port &&
        (a.Method == RemoteConnectionMethod.Ssh
            ? a.Username == b.Username && a.KeyFilePath == b.KeyFilePath &&
                string.Equals(a.SshSubsystem ?? "powershell", b.SshSubsystem ?? "powershell", StringComparison.Ordinal)
            : a.UseSsl == b.UseSsl && a.ConfigurationName == b.ConfigurationName &&
                a.WinRmAuthentication == b.WinRmAuthentication && a.UseExplicitCredential == b.UseExplicitCredential);

    public static IReadOnlyList<RemoteComputer> Recent(IEnumerable<RemoteComputer> computers) =>
        computers.Where(c => c.LastConnectedUtc.HasValue)
            .OrderByDescending(c => c.LastConnectedUtc).ThenBy(c => c.Id).Take(10).ToArray();

    public static IReadOnlyList<RemoteComputer> Search(IEnumerable<RemoteComputer> computers, string? query) =>
        computers.Where(c => string.IsNullOrWhiteSpace(query) ||
            c.Nickname.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
            c.Address.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();

    // Apply only this instance's changes to the latest collection under the settings lock.
    public static List<RemoteComputer> Merge(IReadOnlyList<RemoteComputer> baseline,
        IReadOnlyList<RemoteComputer> requested, IReadOnlyList<RemoteComputer> latest)
    {
        var result = latest.ToDictionary(c => c.Id);
        var before = baseline.ToDictionary(c => c.Id);
        var after = requested.ToDictionary(c => c.Id);
        foreach (var id in before.Keys.Where(id => !after.ContainsKey(id)))
            result.Remove(id);
        foreach (var item in requested)
        {
            if (before.TryGetValue(item.Id, out var original))
            {
                if (item == original || !result.TryGetValue(item.Id, out var current))
                    continue; // A concurrent deletion wins.
                var updated = current with
                {
                    Nickname = item.Nickname != original.Nickname ? item.Nickname : current.Nickname,
                    Address = item.Address != original.Address ? item.Address : current.Address,
                    NormalizedAddress = item.NormalizedAddress != original.NormalizedAddress ? item.NormalizedAddress : current.NormalizedAddress,
                    Username = item.Username != original.Username ? item.Username : current.Username,
                    Port = item.Port != original.Port ? item.Port : current.Port,
                    KeyFilePath = item.KeyFilePath != original.KeyFilePath ? item.KeyFilePath : current.KeyFilePath,
                    SshSubsystem = item.SshSubsystem != original.SshSubsystem ? item.SshSubsystem : current.SshSubsystem,
                    Method = item.Method != original.Method ? item.Method : current.Method,
                    UseSsl = item.UseSsl != original.UseSsl ? item.UseSsl : current.UseSsl,
                    ConfigurationName = item.ConfigurationName != original.ConfigurationName ? item.ConfigurationName : current.ConfigurationName,
                    UseExplicitCredential = item.UseExplicitCredential != original.UseExplicitCredential ? item.UseExplicitCredential : current.UseExplicitCredential,
                    WinRmAuthentication = item.WinRmAuthentication != original.WinRmAuthentication ? item.WinRmAuthentication : current.WinRmAuthentication
                };
                updated = updated with { LastConnectedUtc = MergeHistory(original, item, current, updated) };
                if (result.Values.Any(c => c.Id != item.Id && SameEndpoint(c, updated)))
                    throw new InvalidOperationException("A connection with this address already exists.");
                result[item.Id] = updated;
            }
            else
            {
                if (result.Values.Any(c => c.Id != item.Id && SameEndpoint(c, item)))
                    throw new InvalidOperationException("A connection with this address already exists.");
                result[item.Id] = item;
            }
        }
        return result.Values.ToList();
    }

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null || a >= b ? a : b;

    private static DateTimeOffset? MergeHistory(RemoteComputer original, RemoteComputer requested,
        RemoteComputer current, RemoteComputer merged)
    {
        var currentHistory = SameEndpoint(merged, current) ? current.LastConnectedUtc : null;
        // An unchanged timestamp belongs to the original endpoint. A changed timestamp
        // on the requested endpoint is written by the verified connection observer.
        var requestedHistory = SameEndpoint(merged, requested) &&
            (SameEndpoint(requested, original) || requested.LastConnectedUtc != original.LastConnectedUtc)
            ? requested.LastConnectedUtc : null;
        return Max(requestedHistory, currentHistory);
    }
}
