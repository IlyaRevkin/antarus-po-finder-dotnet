using System.Text;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public sealed class RemoteAccessConfigFileTests
{
    // Все реквизиты синтетические; внешний рабочий конфиг в тестах не используется.
    private const string Server = "assist.example.test:21116";
    private const string Relay = "relay.example.test:21117";
    private const string Key = "synthetic-public-key=";
    private const string Target = "123456789";
    private const string Password = "synthetic-password!";

    [Theory]
    [InlineData("json")]
    [InlineData("nested-json")]
    [InlineData("env")]
    [InlineData("quoted-lines")]
    [InlineData("csv")]
    [InlineData("semicolon-csv")]
    [InlineData("position-lines")]
    [InlineData("position-csv")]
    [InlineData("position-semicolon")]
    [InlineData("position-spaces")]
    [InlineData("position-tabs")]
    public void Parse_ReadsAllFields(string format)
    {
        var content = format switch
        {
            "json" => $$"""{"RendezvousServer":"{{Server}}","RelayServer":"{{Relay}}","Key":"{{Key}}","TargetId":"{{Target}}","Password":"{{Password}}"}""",
            "nested-json" => $$"""{"RustDesk":[{"server":"{{Server}}","relay":"{{Relay}}","key":"{{Key}}","machine":{{Target}},"pwd":"{{Password}}",}]}""",
            "env" => $"# внешний конфиг\n[RustDesk]\nserver={Server}\nrelay={Relay}\nkey={Key}\ntarget={Target}\npass={Password}",
            "quoted-lines" => $"\uFEFF\"rustdesk_rendezvous_server\": \"{Server}\",\n'relay-server' = '{Relay}';\nkey={Key}\nID: {Target}\npassword={Password}",
            "csv" => $"password,target_id,key,relay,server\n\"{Password}\",{Target},{Key},{Relay},{Server}",
            "semicolon-csv" => $"rendezvous;relay_server;public_key;machine_id;pwd\n{Server};{Relay};{Key};{Target};{Password}",
            "position-lines" => $"# серверы, ключ, цель, пароль\n{Server}\r\n{Relay}\r\n{Key}\r\n{Target}\r\n{Password}\r\n",
            "position-csv" => $"{Server},{Relay},{Key},{Target},{Password}",
            "position-semicolon" => $"{Server};{Relay};{Key};{Target};{Password}",
            "position-spaces" => $"{Server} {Relay} {Key} {Target} {Password}",
            "position-tabs" => $"{Server}\t{Relay}\t{Key}\t{Target}\t{Password}",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

        var parsed = RemoteAccessConfigFile.Parse(content);

        Assert.True(parsed.Ok, parsed.Error);
        Assert.Null(parsed.Error);
        Assert.Equal(Server, parsed.RendezvousServer);
        Assert.Equal(Relay, parsed.RelayServer);
        Assert.Equal(Key, parsed.Key);
        Assert.Equal(Target, parsed.TargetId);
        Assert.Equal(Password, parsed.Password);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("target")]
    [InlineData("target_id")]
    [InlineData("machine")]
    [InlineData("Machine ID")]
    [InlineData("RustDeskTargetId")]
    public void Parse_TargetOnly_AllowsExistingServerSettingsAndManualPassword(string name)
    {
        var parsed = RemoteAccessConfigFile.Parse($"{name} = {Target}");

        Assert.True(parsed.Ok, parsed.Error);
        Assert.Equal(Target, parsed.TargetId);
        Assert.Equal("", parsed.Password);
        Assert.Equal("", parsed.RendezvousServer);
        Assert.Equal("", parsed.RelayServer);
        Assert.Equal("", parsed.Key);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("env")]
    [InlineData("csv")]
    [InlineData("position")]
    public void Parse_PasswordIsOptional(string format)
    {
        var content = format switch
        {
            "json" => $$"""{"id":"{{Target}}","password":""}""",
            "env" => $"id={Target}\npassword=",
            "csv" => $"id,password\n{Target},",
            "position" => $"{Server}\n{Relay}\n{Key}\n{Target}",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

        var parsed = RemoteAccessConfigFile.Parse(content);

        Assert.True(parsed.Ok, parsed.Error);
        Assert.Equal(Target, parsed.TargetId);
        Assert.Equal("", parsed.Password);
    }

    [Fact]
    public void Parse_PreservesJsonAndQuotedCsvPasswordPunctuation()
    {
        const string password = "synthetic,;\"password=";
        var json = RemoteAccessConfigFile.Parse(
            $$"""{"id":"{{Target}}","password":"synthetic,;\"password="}""");
        var csv = RemoteAccessConfigFile.Parse($"id;password\n{Target};\"synthetic,;\"\"password=\"");

        Assert.True(json.Ok, json.Error);
        Assert.True(csv.Ok, csv.Error);
        Assert.Equal(password, json.Password);
        Assert.Equal(password, csv.Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \r\n\t")]
    [InlineData("\uFEFF")]
    [InlineData("Это произвольный текст, а не конфиг.")]
    [InlineData("one\ntwo\nthree\nfour\nfive")]
    [InlineData("{}")]
    [InlineData("{\"unrelated\":\"value\"}")]
    [InlineData("id=")]
    [InlineData("server=assist.example.test\nrelay=relay.example.test\nkey=synthetic-key")]
    [InlineData("PK\u0003\u0004archive.zip")]
    public void Parse_RejectsEmptyOrUnrelatedContentWithRussianMessage(string? content)
    {
        var parsed = RemoteAccessConfigFile.Parse(content);

        Assert.False(parsed.Ok);
        Assert.False(string.IsNullOrWhiteSpace(parsed.Error));
        Assert.Matches("[А-Яа-я]", parsed.Error!);
        Assert.Equal("", parsed.TargetId);
        Assert.Equal("", parsed.Key);
        Assert.Equal("", parsed.Password);
    }

    [Fact]
    public void Parse_DoesNotFillMissingNamedTargetByPosition()
    {
        var parsed = RemoteAccessConfigFile.Parse($"server={Server}\n{Relay}\n{Key}\n{Target}\n{Password}");

        Assert.False(parsed.Ok);
        Assert.Contains("ID", parsed.Error);
    }

    [Fact]
    public void Parse_EnforcesUtf8ByteLimit()
    {
        var atLimit = $"id={Target}\n#".PadRight(RemoteAccessConfigFile.MaxReasonableBytes, 'x');
        Assert.True(RemoteAccessConfigFile.Parse(atLimit).Ok);
        Assert.False(RemoteAccessConfigFile.Parse(atLimit + "x").Ok);

        var multibyte = $"id={Target}\n#" + new string('я', RemoteAccessConfigFile.MaxReasonableBytes / 2);
        Assert.True(multibyte.Length < RemoteAccessConfigFile.MaxReasonableBytes);
        Assert.True(Encoding.UTF8.GetByteCount(multibyte) > RemoteAccessConfigFile.MaxReasonableBytes);
        Assert.Contains("слишком большой", RemoteAccessConfigFile.Parse(multibyte).Error);
    }

    [Fact]
    public void ToString_DoesNotRevealKeyOrPassword()
    {
        var parsed = RemoteAccessConfigFile.Parse($"id={Target}\nkey={Key}\npassword={Password}");

        Assert.True(parsed.Ok);
        Assert.DoesNotContain(Key, parsed.ToString());
        Assert.DoesNotContain(Password, parsed.ToString());
        Assert.Contains(Target, parsed.ToString());
    }
}
