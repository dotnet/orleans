using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Orleans.Runtime.Diagnostics;

// Resource ownership diagnostics are separate from the public grain lifecycle sequence.
internal static partial class ActivationTimeoutEvents
{
    internal const string ListenerName = "Orleans.ActivationTimeout";
    private static readonly DiagnosticListener Listener = new(ListenerName);

    internal sealed class Scheduled(
        IGrainContext grainContext,
        CancellationToken callerToken,
        CancellationToken timeoutToken)
    {
        public readonly IGrainContext GrainContext = grainContext;
        public readonly CancellationToken CallerToken = callerToken;
        public readonly CancellationToken TimeoutToken = timeoutToken;
    }

    internal static void EmitScheduled(
        IGrainContext grainContext,
        CancellationToken callerToken,
        CancellationTokenSource timeoutSource,
        ILogger logger)
    {
        if (!Listener.IsEnabled())
        {
            return;
        }

        Emit(grainContext, callerToken, timeoutSource, logger);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Emit(
            IGrainContext grainContext,
            CancellationToken callerToken,
            CancellationTokenSource timeoutSource,
            ILogger logger)
        {
            try
            {
                if (!Listener.IsEnabled(nameof(Scheduled), grainContext))
                {
                    return;
                }

                Listener.Write(nameof(Scheduled), new Scheduled(grainContext, callerToken, timeoutSource.Token));
            }
            catch (Exception exception)
            {
                LogActivationTimeoutDiagnosticFailed(logger, exception, grainContext);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Activation timeout diagnostic callback failed for {Activation}.")]
    private static partial void LogActivationTimeoutDiagnosticFailed(ILogger logger, Exception exception, IGrainContext activation);
}
