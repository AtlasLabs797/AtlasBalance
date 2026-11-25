using AtlasBalance.API.Constants;
using AtlasBalance.API.Logging;
using AtlasBalance.API.Models;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Xunit;

namespace AtlasBalance.API.Tests.Logging;

public sealed class SecurityEventLogTests
{
    [Theory]
    [InlineData(AuditActions.LoginAccessChanged, "PASSWORD_CHANGED", LogEventLevel.Warning)]
    [InlineData(AuditActions.LoginAccessReset, "PASSWORD_RESET", LogEventLevel.Warning)]
    [InlineData(AuditActions.RefreshTokenReuseDetected, "REFRESH_TOKEN_REUSE_DETECTED", LogEventLevel.Error)]
    public void MirrorPreservesAuditIdentifiersWithoutCopyingUserAgent(
        string action, string expectedAction, LogEventLevel level)
    {
        var sink = new RecordingSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        using var factory = new SerilogLoggerFactory(logger);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:MirrorToWindowsEventLog"] = "false"
            })
            .Build();
        var mirror = new SecurityEventLog(factory, configuration);
        var entry = new Auditoria
        {
            Id = Guid.NewGuid(),
            TipoAccion = action,
            EntidadId = Guid.NewGuid(),
            EntidadTipo = "Cuenta\u2028Atlas",
            UserAgent = "private-browser-marker",
            Timestamp = DateTime.UtcNow
        };

        mirror.RegistrarSiEsRelevante(entry);

        sink.Event.Should().NotBeNull();
        var written = sink.Event!;
        written.Level.Should().Be(level);
        written.Properties.Should().NotContainKey("UserAgent");
        written.RenderMessage().Should().ContainAll(
            expectedAction, entry.Id.ToString(), entry.EntidadId.GetValueOrDefault().ToString(), "Cuenta Atlas");
        written.RenderMessage().Should().NotContain("private-browser-marker");
    }

    private sealed class RecordingSink : ILogEventSink
    {
        public LogEvent? Event { get; private set; }

        public void Emit(LogEvent logEvent) => Event = logEvent;
    }
}
