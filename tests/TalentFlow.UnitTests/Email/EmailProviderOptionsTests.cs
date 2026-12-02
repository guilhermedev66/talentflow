using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentFlow.Infrastructure.Email;

namespace TalentFlow.UnitTests.EmailDelivery;

public class EmailProviderOptionsTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static Dictionary<string, string?> ValidSmtp() => new()
    {
        ["Email:Provider"] = "Smtp", ["Email:Smtp:Host"] = "smtp.example.test", ["Email:Smtp:Port"] = "587",
        ["Email:Smtp:Username"] = "svc", ["Email:Smtp:Password"] = "placeholder-from-secret-store",
        ["Email:From"] = "no-reply@example.test", ["Email:PublicBaseUrl"] = "https://app.example.test"
    };

    private static EmailSettings Validate(Dictionary<string, string?> values, string env) =>
        EmailSettings.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new Env(env));

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void A_complete_smtp_configuration_is_accepted_and_confirmation_is_mandatory(string env)
    {
        var settings = Validate(ValidSmtp(), env);
        Assert.Equal(EmailProviderKind.Smtp, settings.Provider);
        Assert.True(settings.RequireConfirmation);
        Assert.Equal("https://app.example.test/", settings.PublicBaseUrl!.AbsoluteUri);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void No_provider_means_the_application_refuses_to_start(string env) =>
        Assert.Contains("Email:Provider", Assert.Throws<InvalidOperationException>(() => Validate([], env)).Message);

    [Theory]
    [InlineData("Production", "Fake")]
    [InlineData("Production", "Sink")]
    [InlineData("Staging", "Sink")]
    [InlineData("Staging", "Fake")]
    public void The_fake_and_the_sink_are_never_a_fallback_outside_development_and_testing(string env, string provider)
    {
        var values = ValidSmtp();
        values["Email:Provider"] = provider;
        Assert.Throws<InvalidOperationException>(() => Validate(values, env));
    }

    [Theory]
    [InlineData("Email:Smtp:Host")]
    [InlineData("Email:Smtp:Username")]
    [InlineData("Email:Smtp:Password")]
    [InlineData("Email:From")]
    [InlineData("Email:PublicBaseUrl")]
    public void Every_required_value_is_checked_by_name(string key)
    {
        var values = ValidSmtp();
        values.Remove(key);
        Assert.Contains(key, Assert.Throws<InvalidOperationException>(() => Validate(values, "Production")).Message);
    }

    [Theory]
    [InlineData("http://app.example.test")]
    [InlineData("https://app.example.test/path")]
    [InlineData("https://app.example.test/?x=1")]
    [InlineData("https://app.example.test/#frag")]
    [InlineData("https://user:pw@app.example.test")]
    [InlineData("https://*.example.test")]
    [InlineData("not a url")]
    public void The_public_base_url_is_an_https_origin_without_path_query_fragment_or_userinfo(string url)
    {
        var values = ValidSmtp();
        values["Email:PublicBaseUrl"] = url;
        Assert.Contains("Email:PublicBaseUrl", Assert.Throws<InvalidOperationException>(() => Validate(values, "Production")).Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("abc")]
    public void The_smtp_port_must_be_a_valid_port(string port)
    {
        var values = ValidSmtp();
        values["Email:Smtp:Port"] = port;
        Assert.Contains("Email:Smtp:Port", Assert.Throws<InvalidOperationException>(() => Validate(values, "Production")).Message);
    }

    [Fact]
    public void Confirmation_cannot_be_turned_off_outside_development_and_testing()
    {
        var values = ValidSmtp();
        values["Email:RequireConfirmation"] = "false";
        Assert.Contains("RequireConfirmation", Assert.Throws<InvalidOperationException>(() => Validate(values, "Production")).Message);
    }

    [Fact]
    public void Testing_defaults_to_the_fake_and_to_confirmed_accounts()
    {
        var settings = Validate([], "Testing");
        Assert.Equal(EmailProviderKind.Fake, settings.Provider);
        Assert.False(settings.RequireConfirmation);
    }

    [Fact]
    public void Development_defaults_to_the_explicit_sink_and_can_opt_into_smtp_and_confirmation()
    {
        Assert.Equal(EmailProviderKind.Sink, Validate([], "Development").Provider);
        var values = new Dictionary<string, string?>
        {
            ["Email:Provider"] = "Smtp", ["Email:Smtp:Host"] = "127.0.0.1", ["Email:Smtp:Port"] = "1025", ["Email:From"] = "dev@localhost.test",
            ["Email:PublicBaseUrl"] = "http://localhost:5173", ["Email:RequireConfirmation"] = "true"
        };
        var settings = Validate(values, "Development");
        Assert.Equal(EmailProviderKind.Smtp, settings.Provider);
        Assert.True(settings.RequireConfirmation);
        Assert.False(settings.Smtp!.UseStartTls);   // Mailpit speaks plain SMTP on loopback
    }

    [Fact]
    public void Smtp_without_credentials_is_only_tolerated_in_development()
    {
        var values = ValidSmtp();
        values.Remove("Email:Smtp:Username"); values.Remove("Email:Smtp:Password");
        Assert.Throws<InvalidOperationException>(() => Validate(values, "Production"));
        Assert.Equal(EmailProviderKind.Smtp, Validate(values, "Development").Provider);
    }

    [Fact]
    public void The_settings_never_print_the_password()
    {
        var text = Validate(ValidSmtp(), "Production").ToString();
        Assert.DoesNotContain("placeholder-from-secret-store", text);
    }
}
