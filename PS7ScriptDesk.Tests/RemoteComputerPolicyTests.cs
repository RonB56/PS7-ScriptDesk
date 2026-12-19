using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Tests;

public sealed class RemoteComputerPolicyTests
{
    private static RemoteComputer Computer(int n) => RemoteComputerPolicy.Validate(new RemoteComputer
    {
        Nickname = "Computer " + n, Address = "host" + n + ".example", Username = "user"
    });

    [Theory]
    [InlineData(" EXAMPLE.COM ", "example.com")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("[2001:0db8:0000::1]", "2001:db8::1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public void Normalizes(string input, string expected) =>
        Assert.Equal(expected, RemoteComputerPolicy.NormalizeAddress(input));

    [Theory]
    [InlineData("127.1")]
    [InlineData("256.0.0.1")]
    [InlineData("01.2.3.4")]
    [InlineData("-oProxyCommand")]
    [InlineData("host'; Write-Output injected")]
    [InlineData("a..b")]
    [InlineData("fe80::1%12")]
    public void RejectsInvalidAddresses(string input) =>
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.NormalizeAddress(input));

    [Fact]
    public void CommandQuotesKeyAndRejectsUnsafeUser()
    {
        var c = Computer(1) with { KeyFilePath = @"C:\keys\O'Brien" };
        var command = RemoteComputerPolicy.ConnectCommand(c);
        Assert.Contains(@"-KeyFilePath 'C:\keys\O''Brien'", command);
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.ConnectCommand(c with { Username = "x';exit" }));
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.ConnectCommand(c with { KeyFilePath = @"C:\keys\bad" + (char)0x2019 }));
    }

    [Fact]
    public void SshSubsystemDefaultsNativelyAndParticipatesInEndpointIdentity()
    {
        var standard = Computer(1);
        Assert.DoesNotContain("-Subsystem", RemoteComputerPolicy.ConnectCommand(standard));
        var custom = standard with { SshSubsystem = "powershell-preview" };
        Assert.Contains("-Subsystem 'powershell-preview'", RemoteComputerPolicy.ConnectCommand(custom));
        Assert.True(RemoteComputerPolicy.SameEndpoint(standard, standard with { SshSubsystem = "powershell" }));
        Assert.False(RemoteComputerPolicy.SameEndpoint(standard, custom));
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.Validate(custom with { SshSubsystem = "bad';exit" }));

        var separate = RemoteComputerPolicy.Merge(Array.Empty<RemoteComputer>(),
            new[] { standard, custom with { Id = Guid.NewGuid(), Nickname = "Computer 1 alternate subsystem" } }, Array.Empty<RemoteComputer>());
        Assert.Equal(2, separate.Count);
        Assert.Throws<InvalidOperationException>(() => RemoteComputerPolicy.Merge(Array.Empty<RemoteComputer>(),
            new[] { standard, standard with { Id = Guid.NewGuid() } }, Array.Empty<RemoteComputer>()));
    }

    [Fact]
    public void RecentIsBoundedButCollectionIsNot()
    {
        var all = Enumerable.Range(1, 10000).Select(Computer).ToArray();
        var successful = all.Take(15).Select((c, i) => c with { LastConnectedUtc = DateTimeOffset.UnixEpoch.AddMinutes(i) });
        var recent = RemoteComputerPolicy.Recent(successful.Concat(all.Skip(15)));
        Assert.Equal(10, recent.Count);
        Assert.Equal("Computer 15", recent[0].Nickname);
        Assert.Equal("Computer 6", recent[9].Nickname);
        Assert.Single(RemoteComputerPolicy.Search(all, "HOST9999.EXAMPLE"));
        Assert.Equal(10000, all.Length);
    }

    [Fact]
    public void MergePreservesOtherInstancesAndHonorsDeletion()
    {
        var a = Computer(1);
        var b = Computer(2);
        var c = Computer(3);
        var result = RemoteComputerPolicy.Merge(new[] { a }, new[] { a with { Nickname = "edited" } }, new[] { b });
        Assert.Equal(new[] { b }, result);
        result = RemoteComputerPolicy.Merge(new[] { a }, Array.Empty<RemoteComputer>(), new[] { a, b, c });
        Assert.Equal(2, result.Count);
        Assert.DoesNotContain(result, x => x.Id == a.Id);
        Assert.Throws<InvalidOperationException>(() => RemoteComputerPolicy.Merge(Array.Empty<RemoteComputer>(),
            new[] { a with { Id = Guid.NewGuid() } }, new[] { a }));
    }

    [Fact]
    public void ReconnectionMovesExistingRecordToTop()
    {
        var a = Computer(1) with { LastConnectedUtc = DateTimeOffset.UnixEpoch };
        var b = Computer(2) with { LastConnectedUtc = DateTimeOffset.UnixEpoch.AddHours(1) };
        var updated = a with { LastConnectedUtc = DateTimeOffset.UnixEpoch.AddHours(2) };
        var merged = RemoteComputerPolicy.Merge(new[] { a, b }, new[] { updated, b }, new[] { a, b });
        Assert.Equal(updated.Id, RemoteComputerPolicy.Recent(merged)[0].Id);
    }

    [Fact]
    public void AddressEditDiscardsOldHistoryEvenWhenSettingsWereUpdatedConcurrently()
    {
        var original = Computer(1) with { LastConnectedUtc = DateTimeOffset.UnixEpoch };
        var edited = original with { Address = "other.example", NormalizedAddress = "other.example", LastConnectedUtc = null };
        var latest = original with { LastConnectedUtc = DateTimeOffset.UnixEpoch.AddHours(1) };
        var result = Assert.Single(RemoteComputerPolicy.Merge(new[] { original }, new[] { edited }, new[] { latest }));
        Assert.Equal("other.example", result.NormalizedAddress);
        Assert.Null(result.LastConnectedUtc);

        var renamed = original with { Nickname = "Renamed" };
        result = Assert.Single(RemoteComputerPolicy.Merge(new[] { original }, new[] { renamed }, new[] { latest }));
        Assert.Equal(latest.LastConnectedUtc, result.LastConnectedUtc);
        result = Assert.Single(RemoteComputerPolicy.Merge(new[] { original }, new[] { renamed }, new[] { edited }));
        Assert.Null(result.LastConnectedUtc);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("port")]
    [InlineData("endpoint")]
    [InlineData("method")]
    public void EndpointChangePreservesOnlyNewlyVerifiedHistory(string change)
    {
        var original = Computer(1) with
        {
            Method = RemoteConnectionMethod.WinRm, Port = 5985,
            LastConnectedUtc = DateTimeOffset.UnixEpoch
        };
        var changed = change switch
        {
            "transport" => original with { UseSsl = true },
            "port" => original with { Port = 5986 },
            "endpoint" => original with { ConfigurationName = "PowerShell.7" },
            _ => original with { Method = RemoteConnectionMethod.Ssh, Port = 22 }
        };
        var concurrent = original with { LastConnectedUtc = DateTimeOffset.UnixEpoch.AddHours(1) };
        var verified = changed with { LastConnectedUtc = DateTimeOffset.UnixEpoch.AddHours(2) };
        var result = Assert.Single(RemoteComputerPolicy.Merge(new[] { original }, new[] { verified }, new[] { concurrent }));
        Assert.Equal(verified.LastConnectedUtc, result.LastConnectedUtc);
        result = Assert.Single(RemoteComputerPolicy.Merge(new[] { original }, new[] { changed }, new[] { concurrent }));
        Assert.Null(result.LastConnectedUtc);
        result = Assert.Single(RemoteComputerPolicy.Merge(new[] { original },
            new[] { changed with { LastConnectedUtc = null } }, new[] { concurrent }));
        Assert.Null(result.LastConnectedUtc);
    }

    [Fact]
    public void WinRmAuthenticationIsExplicitAndUnknownMethodsCannotReconnect()
    {
        var computer = Computer(1) with { Method = RemoteConnectionMethod.WinRm, Port = 5985,
            WinRmAuthentication = "Kerberos", UseExplicitCredential = true };
        Assert.Contains("-Authentication Kerberos", RemoteComputerPolicy.ConnectCommand(computer));
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.ConnectCommand(computer with { WinRmAuthentication = null }));
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.ConnectCommand(computer with { WinRmAuthentication = "unsupported" }));
        Assert.False(RemoteComputerPolicy.SameEndpoint(computer, computer with { WinRmAuthentication = "Negotiate" }));
    }

    [Theory]
    [InlineData(false, 5985, "Microsoft.PowerShell")]
    [InlineData(true, 5986, "PowerShell.7")]
    [InlineData(true, 12345, "Custom.Endpoint")]
    public void WinRmBuildsNativeCommands(bool ssl, int port, string endpoint)
    {
        var computer = new RemoteComputer
        {
            Nickname = "Windows", Address = "SERVER.example", Method = RemoteConnectionMethod.WinRm,
            Port = port, UseSsl = ssl, ConfigurationName = endpoint
        };
        var command = RemoteComputerPolicy.ConnectCommand(computer);
        Assert.Contains("Enter-PSSession -ComputerName 'server.example'", command);
        Assert.Contains("-Port " + port, command);
        Assert.Contains("-ConfigurationName '" + endpoint + "'", command);
        Assert.Equal(ssl, command.Contains("-UseSSL"));
        Assert.DoesNotContain("Get-Credential", command);
        var explicitCommand = RemoteComputerPolicy.ConnectCommand(computer with { UseExplicitCredential = true });
        Assert.Contains("Get-Credential -ErrorAction Stop", explicitCommand);
        Assert.Contains("if ($null -ne $__ps7sdCredential", explicitCommand);
        Assert.Contains("finally { Remove-Variable", explicitCommand);
        Assert.Contains("-Credential $__ps7sdCredential", explicitCommand);
    }

    [Fact]
    public void LegacySettingsDefaultToSshAndEndpointChangesClearHistory()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<RemoteComputer>(
            """{"Nickname":"Old","Address":"host","NormalizedAddress":"host","Username":"user","Port":22}""")!;
        Assert.Equal(RemoteConnectionMethod.Ssh, old.Method);
        var original = old with { LastConnectedUtc = DateTimeOffset.UnixEpoch };
        var winrm = original with { Method = RemoteConnectionMethod.WinRm, Port = 5985 };
        var merged = Assert.Single(RemoteComputerPolicy.Merge(new[] { original }, new[] { winrm }, new[] { original }));
        Assert.Null(merged.LastConnectedUtc);
        var renamed = merged with { Nickname = "Renamed", LastConnectedUtc = DateTimeOffset.UnixEpoch };
        merged = Assert.Single(RemoteComputerPolicy.Merge(new[] { winrm }, new[] { renamed }, new[] { winrm }));
        Assert.Equal(DateTimeOffset.UnixEpoch, merged.LastConnectedUtc);
        Assert.Throws<ArgumentException>(() => RemoteComputerPolicy.ConnectCommand(winrm with { ConfigurationName = "bad';exit" }));
    }

    [Fact]
    public void CancelledCredentialPromptDoesNotInvokeEnterPSSession()
    {
        var command = RemoteComputerPolicy.ConnectCommand(new RemoteComputer
        {
            Nickname = "Windows", Address = "server.example", Method = RemoteConnectionMethod.WinRm,
            Port = 5985, UseExplicitCredential = true
        });
        using var shell = System.Management.Automation.PowerShell.Create();
        shell.AddScript("function Get-Credential { $null }; function Enter-PSSession { throw 'Unexpected connection' }; " + command);
        shell.Invoke();
        Assert.False(shell.HadErrors);
    }
}
