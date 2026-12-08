using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Runtime;

namespace Orleans.Durable.Journaling;

internal sealed class JournaledStateManagerShared
{
    public JournaledStateManagerShared(
        ILogger<JournaledStateManager> logger,
        IOptions<JournaledStateManagerOptions> options,
        [FromKeyedServices(JournalingTimeProviderNames.Journaling)] TimeProvider timeProvider,
        IServiceProvider serviceProvider,
        JournalingInstruments? instruments = null)
        : this(logger, CreateOptions(options), timeProvider, instruments, serviceProvider)
    {
    }

    private JournaledStateManagerShared(
        ILogger<JournaledStateManager> logger,
        JournaledStateManagerOptions options,
        TimeProvider timeProvider,
        JournalingInstruments? instruments,
        IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        Logger = logger;
        Options = options;
        TimeProvider = timeProvider;
        Instruments = instruments ?? JournalingInstruments.CreateForDirectConstruction();
        ServiceProvider = serviceProvider;
        JournalFormat = JournalFormatServices.GetRequiredJournalFormat(serviceProvider, options.JournalFormatKey);
    }

    public ILogger<JournaledStateManager> Logger { get; }

    public JournaledStateManagerOptions Options { get; }

    public TimeProvider TimeProvider { get; }
    public JournalingInstruments Instruments { get; }

    public IServiceProvider ServiceProvider { get; }

    public IJournalFormat JournalFormat { get; }

    public string JournalFormatKey => Options.JournalFormatKey;

    public TimeSpan RetirementGracePeriod => Options.RetirementGracePeriod;

    private static JournaledStateManagerOptions CreateOptions(IOptions<JournaledStateManagerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var value = options.Value;
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNegative(value.CompactionAppendCountThreshold);
        ArgumentOutOfRangeException.ThrowIfNegative(value.CompactionSizeThreshold);
        return new()
        {
            JournalFormatKey = JournalFormatServices.ValidateJournalFormatKey(value.JournalFormatKey),
            CompactionAppendCountThreshold = value.CompactionAppendCountThreshold,
            CompactionSizeThreshold = value.CompactionSizeThreshold,
            RetirementGracePeriod = value.RetirementGracePeriod,
        };
    }
}
