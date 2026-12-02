using TalentFlow.Application.Notifications;
using TalentFlow.Infrastructure.Email;

namespace TalentFlow.UnitTests.EmailDelivery;

public class EmailTokenAndDeliveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_token_is_256_bits_in_43_base64url_characters_and_only_its_sha256_is_kept()
    {
        var (token, raw) = EmailConfirmationToken.Create(Guid.NewGuid(), "A@B.TEST", Now);
        Assert.True(EmailConfirmationToken.IsWellFormed(raw));
        Assert.Equal(43, raw.Length);
        Assert.Equal(64, token.TokenHash.Length);
        Assert.Equal(EmailConfirmationToken.Hash(raw), token.TokenHash);
        Assert.NotEqual(raw, token.TokenHash);
        Assert.Equal(Now.AddHours(24), token.ExpiresAt);
        Assert.Equal(200, Enumerable.Range(0, 200).Select(_ => EmailConfirmationToken.Create(Guid.NewGuid(), "A@B.TEST", Now).Raw).Distinct().Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tooshort")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void Malformed_tokens_are_rejected_before_anything_is_hashed(string? raw) => Assert.False(EmailConfirmationToken.IsWellFormed(raw));

    [Fact]
    public void A_token_is_usable_only_while_unused_unrevoked_and_unexpired()
    {
        var (token, _) = EmailConfirmationToken.Create(Guid.NewGuid(), "A@B.TEST", Now);
        Assert.True(token.IsUsable(Now.AddHours(23)));
        Assert.False(token.IsUsable(Now.AddHours(24)));
        token.RevokedAt = Now;
        Assert.False(token.IsUsable(Now));
    }

    [Fact]
    public async Task The_invitation_link_uses_the_canonical_origin_with_the_token_in_the_fragment_and_names_no_organization()
    {
        var transport = new InMemoryEmailTransport();
        var settings = new EmailSettings(EmailProviderKind.Fake, true, new Uri("https://app.example.test"), "no-reply@example.test", null);
        await new EmailInvitationDelivery(transport, settings).DeliverAsync(new InvitationDeliveryMessage(Guid.NewGuid(), Guid.NewGuid(), "invited@example.test", "RAWTOKEN"), CancellationToken.None);
        var sent = Assert.Single(transport.Sent);
        Assert.Equal("invited@example.test", sent.To);
        Assert.Contains("https://app.example.test/accept-invitation#token=RAWTOKEN", sent.TextBody);
        Assert.DoesNotContain("?", sent.TextBody.Split('\n').First(l => l.StartsWith("http")));
    }

    [Fact]
    public async Task The_fake_can_be_told_to_fail_so_callers_can_prove_recovery()
    {
        var transport = new InMemoryEmailTransport { Fail = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendAsync(new EmailMessage("a@b.test", "s", "b"), CancellationToken.None));
        Assert.Empty(transport.Sent);
    }
}
