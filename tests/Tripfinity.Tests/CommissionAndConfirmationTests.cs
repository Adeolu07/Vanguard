using System.Net;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Tables;
using Tripfinity.Services;
using Tripfinity.Utilities;
using Microsoft.AspNetCore.DataProtection;

namespace Tripfinity.Tests;

public class CommissionAndConfirmationTests
{
    [Theory]
    [InlineData(null, "first")]
    [InlineData("second@example.com", "second")]
    [InlineData("typo@example.com", null)]
    [InlineData("rider@example.com", null)]
    public async Task Commission_goes_to_the_named_admin_or_the_first_with_a_wallet(string? configured, string? expected)
    {
        using var db = new TestDatabase();
        await db.AddUserAsync("nowallet@example.com", "CorrectHorse1", "Admin", walletId: null);
        await db.AddUserAsync("rider@example.com", "CorrectHorse1", walletId: "rider");
        await db.AddUserAsync("first@example.com", "CorrectHorse1", "Admin", walletId: "first");
        await db.AddUserAsync("second@example.com", "CorrectHorse1", "Admin", walletId: "second");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Commission:AdminEmail"] = configured }).Build();

        Assert.Equal(expected, await new AdminService(db.Context, new UnusedWalletService(), config).GetAdminWalletIdAsync());
    }

    private static AuthService Auth(TestDatabase db, FakeNotifier notifier) =>
        new(db.Context, new PasswordHasher<User>(), notifier,
            new WalletProvisioner(new UnusedWalletService(), NullLogger<WalletProvisioner>.Instance),
            new PayoutAccountVerifier(new FakeCipService(), NullLogger<PayoutAccountVerifier>.Instance), NullLogger<AuthService>.Instance);

    [Theory]
    [InlineData(-1, true)]
    [InlineData(5, false)]
    public async Task An_expired_link_is_replaced_and_a_live_one_sent_again(int hoursLeft, bool replaced)
    {
        using var db = new TestDatabase();
        var user = await db.AddUserAsync("rider@example.com", "CorrectHorse1", confirmed: false, active: false);
        user.EmailConfirmationToken = "old";
        user.ConfirmationTokenExpiry = DateTime.UtcNow.AddHours(hoursLeft);
        await db.Context.SaveChangesAsync();
        var notifier = new FakeNotifier();
        var auth = Auth(db, notifier);

        await auth.ResendConfirmationAsync(user.Email);
        await auth.ResendConfirmationAsync(user.Email); // within the minute

        Assert.Single(notifier.Confirmations);
        Assert.Equal(replaced, user.EmailConfirmationToken != "old");
        Assert.True(await auth.ConfirmEmailAsync(user.Id, user.EmailConfirmationToken));
    }

    [Fact]
    public async Task Confirmed_and_unknown_addresses_get_the_same_answer_and_no_email()
    {
        using var db = new TestDatabase();
        await db.AddUserAsync("done@example.com", "CorrectHorse1");
        var notifier = new FakeNotifier();
        var auth = Auth(db, notifier);

        var confirmed = await auth.ResendConfirmationAsync("done@example.com");
        var unknown = await auth.ResendConfirmationAsync("nobody@example.com");

        Assert.Equal(confirmed.Message, unknown.Message);
        Assert.Empty(notifier.Confirmations);
    }

    [Fact]
    public async Task Every_payout_attempt_has_its_own_reference()
    {
        using var db = new TestDatabase();
        var bank = new Bank();
        var config = new ConfigurationBuilder().Build();
        var tokens = new ExternalTokenStore(db.Context, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<ExternalTokenStore>.Instance, new EphemeralDataProtectionProvider());
        var service = new FastChannelService(new HttpClient(bank) { BaseAddress = new Uri("http://bank.test/") },
            NullLogger<FastChannelService>.Instance, config, tokens);

        for (var i = 0; i < 50; i++)
            await service.SinglePostAsync(new TransactionDetails
            {
                CreditAccount = "1", CreditAccountName = "A", CreditBankCode = "1", Narration = "n", Amount = 1
            });

        Assert.Equal(50, bank.References.Distinct().Count());
        Assert.All(bank.References, r => Assert.Matches("^TRC-[0-9A-F]{20}$", r));
    }

    private sealed class Bank : HttpMessageHandler
    {
        public List<string> References { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("SinglePost"))
                References.Add((string)JObject.Parse(await request.Content!.ReadAsStringAsync(token))["TraceId"]!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"responseHeader":{"responseCode":"00","responseMessage":"ok"},"token":"t","key":"k","expiryDate":"2099-01-01"}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
