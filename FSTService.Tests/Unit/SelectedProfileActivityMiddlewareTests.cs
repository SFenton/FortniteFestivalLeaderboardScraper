using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class SelectedProfileActivityMiddlewareTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valid_selection_is_recorded_under_a_verified_write_lease(bool band)
    {
        var meta = Substitute.For<IMetaDatabase>();
        var lease = Substitute.For<IRegistrationMutationLease>();
        meta.TryAcquireRegistrationMutationLeaseAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(lease));
        var context = Selection(band);

        await SelectedProfileActivityMiddleware.RecordActivityIfNeededAsync(
            context, meta, Coordinator(meta), false);

        await lease.Received(2).VerifyHeldAsync(Arg.Any<CancellationToken>());
        await lease.Received(1).DisposeAsync();
        if (band)
        {
            meta.Received(1).RegisterSelectedBandActivity("Band_Duets", "a:b", "band");
            meta.DidNotReceive().TouchWebRegistrationActivity(Arg.Any<string>());
        }
        else
        {
            meta.Received(1).TouchWebRegistrationActivity("account");
            meta.DidNotReceive().RegisterSelectedBandActivity(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
        }
    }

    [Theory]
    [InlineData("rollout")]
    [InlineData("maintenance")]
    [InlineData("server-error")]
    [InlineData("non-api")]
    [InlineData("missing-selection")]
    [InlineData("no-coordinator")]
    public async Task Blocked_requests_never_attempt_registration(string reason)
    {
        var meta = Substitute.For<IMetaDatabase>();
        var context = Selection(false);
        if (reason == "server-error") context.Response.StatusCode = 500;
        if (reason == "non-api") context.Request.Path = "/other";
        if (reason == "missing-selection") context.Request.Headers.Clear();

        await SelectedProfileActivityMiddleware.RecordActivityIfNeededAsync(
            context, meta, reason == "no-coordinator" ? null : Coordinator(meta),
            reason == "rollout", reason == "maintenance");

        _ = meta.DidNotReceive().TryAcquireRegistrationMutationLeaseAsync(Arg.Any<CancellationToken>());
        meta.DidNotReceive().TouchWebRegistrationActivity(Arg.Any<string>());
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("fence")]
    [InlineData("cancelled")]
    public async Task Expected_write_fences_and_request_cancellation_do_not_fail_the_response(string reason)
    {
        var meta = Substitute.For<IMetaDatabase>();
        using var cts = new CancellationTokenSource();
        Exception exception = reason switch
        {
            "blocked" => new RegistrationMutationBlockedException(),
            "fence" => new PostgresException("Registration mutation rejected by fence", "ERROR", "ERROR", "55000"),
            _ => new OperationCanceledException(),
        };
        meta.TryAcquireRegistrationMutationLeaseAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IRegistrationMutationLease>(exception));
        if (reason == "cancelled") cts.Cancel();

        await SelectedProfileActivityMiddleware.RecordActivityIfNeededAsync(
            Selection(false), meta, Coordinator(meta), false, ct: cts.Token);

        meta.DidNotReceive().TouchWebRegistrationActivity(Arg.Any<string>());
    }

    [Fact]
    public async Task Unrelated_database_failure_is_not_swallowed()
    {
        var meta = Substitute.For<IMetaDatabase>();
        var failure = new PostgresException("other failure", "ERROR", "ERROR", "55000");
        meta.TryAcquireRegistrationMutationLeaseAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IRegistrationMutationLease>(failure));
        var thrown = await Assert.ThrowsAsync<PostgresException>(() =>
            SelectedProfileActivityMiddleware.RecordActivityIfNeededAsync(
                Selection(false), meta, Coordinator(meta), false));
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task Invoke_runs_next_but_skips_services_when_startup_mutations_are_not_ready()
    {
        var called = false;
        using var services = new ServiceCollection()
            .AddSingleton(new FSTService.StartupPublicationReadOnlyState())
            .BuildServiceProvider();
        var context = Selection(false);
        context.RequestServices = services;
        var middleware = new SelectedProfileActivityMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }, Options.Create(new FSTService.ScraperOptions()));

        await middleware.InvokeAsync(context);

        Assert.True(called);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(500, false)]
    public async Task Invoke_records_only_after_a_successful_downstream_response(int status, bool expectedWrite)
    {
        var meta = Substitute.For<IMetaDatabase>();
        var lease = Substitute.For<IRegistrationMutationLease>();
        meta.TryAcquireRegistrationMutationLeaseAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(lease));
        using var services = new ServiceCollection()
            .AddSingleton<IMetaDatabase>(meta)
            .AddSingleton(Coordinator(meta))
            .BuildServiceProvider();
        var context = Selection(false);
        context.RequestServices = services;
        var middleware = new SelectedProfileActivityMiddleware(http =>
        {
            meta.DidNotReceive().TouchWebRegistrationActivity(Arg.Any<string>());
            http.Response.StatusCode = status;
            return Task.CompletedTask;
        }, Options.Create(new FSTService.ScraperOptions()));

        await middleware.InvokeAsync(context);

        meta.Received(expectedWrite ? 1 : 0).TouchWebRegistrationActivity("account");
    }

    [Theory]
    [InlineData("/api/sync")]
    [InlineData("/api/sync/subjects")]
    [InlineData("/api/sync/offline/v1/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("/api/sync/ws?v=2")]
    public async Task All_three_valid_selected_header_shapes_never_write_on_sync(string path)
    {
        var meta=Substitute.For<IMetaDatabase>();
        foreach(var shape in Enumerable.Range(0,3))
        {
            var context=new DefaultHttpContext(); context.Request.Path=path.Split('?')[0];
            switch(shape)
            {
                case 0: context.Request.Headers["X-FST-Selected-Profile-Type"]="player"; context.Request.Headers["X-FST-Selected-Profile-Id"]="account"; break;
                case 1: context.Request.Headers["X-FST-Selected-Player"]="account"; break;
                case 2: context.Request.Headers["X-FST-Selected-Profile-Type"]="band"; context.Request.Headers["X-FST-Selected-Band-Id"]="band"; context.Request.Headers["X-FST-Selected-Band-Type"]="Band_Duets"; context.Request.Headers["X-FST-Selected-Band-Team-Key"]="a:b"; break;
            }
            Assert.True(SelectedProfileHeaders.TryParse(context.Request.Headers,out _));
            await SelectedProfileActivityMiddleware.RecordActivityIfNeededAsync(context,meta,null,false);
            meta.DidNotReceive().TouchWebRegistrationActivity(Arg.Any<string>());
            meta.DidNotReceive().RegisterSelectedBandActivity(Arg.Any<string>(),Arg.Any<string>(),Arg.Any<string>());
        }
    }

    private static RegistrationMutationCoordinator Coordinator(IMetaDatabase meta) =>
        new(meta, Substitute.For<IPathDataStore>(), Substitute.For<ISongInstrumentSupportCache>());

    private static DefaultHttpContext Selection(bool band)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/songs";
        if (band)
        {
            context.Request.Headers["X-FST-Selected-Profile-Type"] = "band";
            context.Request.Headers["X-FST-Selected-Band-Id"] = "band";
            context.Request.Headers["X-FST-Selected-Band-Type"] = "Band_Duets";
            context.Request.Headers["X-FST-Selected-Band-Team-Key"] = "a:b";
        }
        else
        {
            context.Request.Headers["X-FST-Selected-Player"] = "account";
        }
        return context;
    }
}
