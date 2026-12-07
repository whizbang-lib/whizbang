// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Tests.ValueObjects;
using Whizbang.Core.Validation;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Validation;

/// <summary>
/// The stream id of a row the inbox writes (#2549, #2898): reported as a stream id named by its stored type, except the
/// row of a composite. A composite is transport packaging, expanded into its children before anything is stored, and its
/// own stream id is the lane it rides, such as the broker session a repair answer's origin derives as a UUIDv5; each
/// child's stream id is reported where the fan-out writes it.
/// </summary>
[Category("Validation")]
[Category("GuidOrdering")]
public class GuidOrderingInboxStreamIdTests {
  private const string ENTRY_POINT = "Test.InboxWrite";

  private static readonly string _bundleName = TypeNameFormatter.Format(typeof(RedeliveryComposite));
  private static readonly string _strictName = TypeNameFormatter.Format(typeof(StrictStreamProbeNoted));

  private static (GuidOrderingValidator Validator, CollectingLogger Logger, System.Diagnostics.Metrics.Meter Meter, TestMeterFactory Factory)
      _validator(GuidOrderingSeverity streamSeverity) {
    var factory = new TestMeterFactory();
    var metrics = new GuidOrderingMetrics(new WhizbangMetrics(factory));
    var logger = new CollectingLogger();
    var options = new WhizbangOptions { StreamIdOrderingViolationSeverity = streamSeverity };
    return (new GuidOrderingValidator(options, logger, metrics), logger, factory.CreatedMeters[0], factory);
  }

  [Test]
  [Arguments(GuidOrderingSeverity.Error)]
  [Arguments(GuidOrderingSeverity.Warning)]
  public async Task ARepairAnswersBundle_OnTheSessionItsOriginDerives_IsNeverReportedAsync(GuidOrderingSeverity streamSeverity) {
    var (validator, logger, meter, factory) = _validator(streamSeverity);
    using (factory) {
      var session = RedeliveryPump.AnswerSessionFor(TrackedGuid.New(), "inbox.repair", "receiver-svc", scope: null);

      validator.ReportInboxStreamId(_row(session, _bundleName, _flagsOf(new RedeliveryComposite(), _bundleName)), ENTRY_POINT);

      await Assert.That(session.Version).IsEqualTo(5).Because("the premise: the origin derives the session as a UUIDv5");
      await Assert.That(logger.Entries).IsEmpty();
      await Assert.That(ProbeMeterReader.ReadTotal(meter, GuidOrderingMetrics.NON_V7_STREAM_IDS)).IsEqualTo(0);
    }
  }

  [Test]
  public async Task ARowThatIsNotAComposite_IsReportedAsAnyStreamIdIsAsync() {
    var (validator, logger, meter, factory) = _validator(GuidOrderingSeverity.Warning);
    using (factory) {
      validator.ReportInboxStreamId(_row(NonTimeOrderedGuidShapes.V5, _strictName, EventFlags.None), ENTRY_POINT);

      await Assert.That(logger.Entries).Count().IsEqualTo(1);
      await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Warning);
      await Assert.That(logger.Entries[0].Message).Contains(NonTimeOrderedGuidShapes.V5.ToString()).And.Contains(_strictName);
      await Assert.That(ProbeMeterReader.ReadTotal(meter, GuidOrderingMetrics.NON_V7_STREAM_IDS)).IsEqualTo(1);
    }
  }

  [Test]
  public async Task ARowThatIsNotAComposite_IsRefusedAtErrorAsync() {
    var (validator, _, _, factory) = _validator(GuidOrderingSeverity.Error);
    using (factory) {
      var thrown = Assert.Throws<GuidOrderingException>(
        () => validator.ReportInboxStreamId(_row(NonTimeOrderedGuidShapes.V8, _strictName, EventFlags.None), ENTRY_POINT));

      await Assert.That(thrown.Id).IsEqualTo(NonTimeOrderedGuidShapes.V8);
      await Assert.That(thrown.EntryPoint).IsEqualTo(ENTRY_POINT);
    }
  }

  [Test]
  public async Task ARowWithoutAStream_IsNotReportedAsync() {
    var (validator, logger, _, factory) = _validator(GuidOrderingSeverity.Error);
    using (factory) {
      validator.ReportInboxStreamId(_row(null, _strictName, EventFlags.None), ENTRY_POINT);

      await Assert.That(logger.Entries).IsEmpty();
    }
  }

  [Test]
  public async Task ANullRow_ThrowsAsync() {
    var (validator, _, _, factory) = _validator(GuidOrderingSeverity.Warning);
    using (factory) {
      var thrown = Assert.Throws<ArgumentNullException>(() => validator.ReportInboxStreamId(null!, ENTRY_POINT));

      await Assert.That(thrown.ParamName).IsEqualTo("message");
    }
  }

  [Test]
  public async Task ARepairAnswersBundle_IsFlaggedACompositeByTheCatalogAsItIsReceivedAsync() {
    // The premise of the rule on the receive path: the generated catalog stamps the bundle's type a composite, and a
    // received row's flags come from it first.
    var flags = _flagsOf(payload: null, _bundleName);

    await Assert.That((flags & EventFlags.Composite) != 0).IsTrue();
  }

  private static EventFlags _flagsOf(object? payload, string wireTypeName) =>
    EventFlagsDeriver.Derive(payload, wireTypeName, new EventMarkerResolver(new Whizbang.Core.Generated.GeneratedMessageTypeCatalog()), ephemeralModeResolver: null);

  private static InboxMessage _row(Guid? stream, string messageType, EventFlags flags) {
    var id = TrackedGuid.New().Value;
    return new InboxMessage {
      MessageId = id,
      HandlerName = "ProbeHandler",
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = new MessageId(id),
        DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
        Hops = [],
        Payload = JsonElement.Parse("{}"),
      },
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = messageType,
      StreamId = stream,
      Flags = flags,
    };
  }

  private sealed class CollectingLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
  }
}
