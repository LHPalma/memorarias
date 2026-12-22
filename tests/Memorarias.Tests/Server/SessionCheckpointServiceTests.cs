using Memorarias.Application.Abstractions;
using Memorarias.Application.Sessions;
using Memorarias.Domain.Sessions;
using Memorarias.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Memorarias.Tests.Server;

public sealed class SessionCheckpointServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Servidor_salva_e_depois_encerra_a_sessao_sem_nenhum_session_end()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var project = _dir.Combine("repos", "loja");
        Directory.CreateDirectory(project);
        await using var app = ServerHost.Build(new MemorariasPaths(_dir.Combine("home")), configure: b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton<TimeProvider>(clock);
            b.Services.AddSingleton(new SessionCheckpointOptions(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(60)));
        });
        await app.StartAsync();
        await app.Services.GetRequiredService<IngestHookEvent>()
            .ExecuteAsync(new HookEvent("UserPromptSubmit", "claude-code", "s1", project, "k1", Prompt: "sem exit"));
        var store = app.Services.GetRequiredService<ISessionStore>();
        var wiki = _dir.Combine("home", "wiki");

        await AdvanceUntil(clock, () => Task.FromResult(Directory.EnumerateFiles(wiki, "s1.md", SearchOption.AllDirectories).Any()));
        await AdvanceUntil(clock, async () => (await store.GetSessionAsync(SessionId.Parse("s1"), default))!.IsEnded);

        await app.StopAsync();
    }

    private static async Task AdvanceUntil(FakeTimeProvider clock, Func<Task<bool>> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condition()) return;
            clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20);
        }
        Assert.Fail("o servidor não fez o salvamento periódico a tempo");
    }

    [Theory]
    [InlineData(null, null, 10, 60)]
    [InlineData("20", "120", 20, 120)]
    [InlineData("0", "0", null, null)]
    [InlineData("-5", "abc", 10, 60)]
    [InlineData("99999999", "", 10, 60)]
    public void Le_os_minutos_do_ambiente(string? interval, string? idle, int? expectedInterval, int? expectedIdle)
    {
        var options = SessionCheckpointOptions.Resolve(name => name == SessionCheckpointOptions.IntervalVariable ? interval : idle);

        Assert.Equal(expectedInterval, (int?)options.Interval?.TotalMinutes);
        Assert.Equal(expectedIdle, (int?)options.IdleAfter?.TotalMinutes);
    }
}
