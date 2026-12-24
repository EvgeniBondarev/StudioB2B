using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using StudioB2B.Domain.Entities;
using StudioB2B.Domain.Options;
using StudioB2B.Infrastructure.Interfaces;
using StudioB2B.Infrastructure.Persistence.Tenant;
using StudioB2B.Infrastructure.Services;
using Xunit;

namespace StudioB2B.Tests.Unit.Auth;

public class Studio2SsoServiceTests
{
    private const string Secret = "0123456789012345678901234567890123";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private readonly DbContextOptions<TenantDbContext> _dbOptions =
        new DbContextOptionsBuilder<TenantDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private TenantDbContext Db() => new(_dbOptions, currentUserProvider: null);

    private (Studio2SsoService Service, Handler Handler) Create(
        Func<HttpRequestMessage, HttpResponseMessage> respond, string subdomain = "interparts")
    {
        var handler = new Handler(respond);
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(Studio2SsoService.HttpClientName)).Returns(() => new HttpClient(handler, false));
        var tenant = new Mock<ITenantProvider>();
        tenant.SetupGet(t => t.IsResolved).Returns(true);
        tenant.SetupGet(t => t.Subdomain).Returns(subdomain);
        var factory = new Mock<ITenantDbContextFactory>();
        factory.Setup(f => f.CreateDbContext()).Returns(Db);
        var account = new AccountService(factory.Object, Mock.Of<IEmailService>(), tenant.Object,
            NullLogger<AccountService>.Instance);
        var options = Options.Create(new Studio2SsoOptions
        {
            Url = "https://studio2.test", Secret = Secret, Tenant = "interparts"
        });
        return (new Studio2SsoService(options, http.Object, tenant.Object, factory.Object, account,
            NullLogger<Studio2SsoService>.Instance), handler);
    }

    private static HttpResponseMessage User(bool isAdmin, string email = "Ivan@Test.local") => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            userId = "s2-1", email, name = "Ivan", isAdmin, securityStamp = "stamp"
        })
    };

    [Fact]
    public async Task New_user_is_created_without_permissions()
    {
        var (service, handler) = Create(_ => User(isAdmin: false));

        var result = await service.SignInAsync("ticket");

        result.Account.Should().NotBeNull();
        result.Account!.Email.Should().Be("ivan@test.local");
        result.Account.IsFullAccess.Should().BeFalse();
        result.Account.RoleNames.Should().BeEmpty();
        result.Studio2UserId.Should().Be("s2-1");
        handler.Requests.Single().Headers.GetValues("X-Sso-Secret").Should().Equal(Secret);
        await using var db = Db();
        (await db.Users.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Studio2_admin_gets_full_access_once()
    {
        var (service, _) = Create(_ => User(isAdmin: true));

        await service.SignInAsync("first");
        var result = await service.SignInAsync("second");

        result.Account!.IsFullAccess.Should().BeTrue();
        await using var db = Db();
        (await db.Users.CountAsync()).Should().Be(1);
        (await db.UserPermissions.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Disabled_or_deleted_user_stays_out(bool isActive, bool isDeleted)
    {
        await using (var db = Db())
        {
            db.Users.Add(new TenantUser
            {
                Id = Guid.NewGuid(), Email = "ivan@test.local", HashPassword = "x", FirstName = "I", LastName = "",
                IsActive = isActive, IsDeleted = isDeleted
            });
            await db.SaveChangesAsync();
        }

        var (service, _) = Create(_ => User(isAdmin: true));
        var result = await service.SignInAsync("ticket");

        result.Account.Should().BeNull();
        result.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Used_ticket_is_refused()
    {
        var (service, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.Gone));
        (await service.SignInAsync("ticket")).Account.Should().BeNull();
    }

    [Fact]
    public async Task Other_tenant_never_calls_studio2()
    {
        var (service, handler) = Create(_ => User(isAdmin: true), subdomain: "another");

        service.IsEnabled.Should().BeFalse();
        (await service.SignInAsync("ticket")).Account.Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unreachable_studio2_does_not_end_a_session()
    {
        var (service, _) = Create(_ => User(isAdmin: false));
        var userId = (await service.SignInAsync("ticket")).Account!.UserId;
        var (broken, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        (await broken.IsStillActiveAsync("s2-1", "stamp", userId)).Should().BeNull();
    }
}
