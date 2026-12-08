using Orleans.CodeGeneration;
using Orleans.Concurrency;

namespace TestVersionGrainInterfaces
{
#if VERSION_1
    [Version(1)]
#else
    [Version(2)]
#endif
    public interface IVersionUpgradeTestGrain : IGrainWithIntegerKey
    {
        Task<int> GetVersion();

        Task<int> ProxyGetVersion(IVersionUpgradeTestGrain other);

        Task<int> ProxyCallVersion2Method(IVersionUpgradeTestGrain other);

        Task<int> ProxyCallCancellableVersion2Method(
            IVersionUpgradeTestGrain other,
            CancellationToken cancellationToken);

        Task ProxyCallVersion2OneWayMethod(
            IVersionUpgradeTestGrain other,
            IVersionUpgradeTestObserver deliveryObserver);

        Task WaitForRelease(IVersionUpgradeTestObserver observer);

        [AlwaysInterleave]
        Task<int> GetWaitingCount();

        Task<bool> LongRunningTask(TimeSpan taskTime);

#if !VERSION_1
        Task<int> Version2Method(Version2Request request);

        Task<int> CancellableVersion2Method(Version2Request request, CancellationToken cancellationToken);

        [OneWay]
        Task Version2OneWayMethod(IVersionUpgradeTestObserver observer);
#endif
    }

    public interface IVersionUpgradeTestObserver : IGrainObserver
    {
        Task WaitForRelease();
    }

#if !VERSION_1
    [GenerateSerializer]
    public sealed class Version2Request
    {
        [Id(0)]
        public int Value { get; set; }
    }
#endif

#if VERSION_1
    [Version(1)]
#else
    [Version(2)]
#endif
    public interface IVersionPlacementTestGrain : IGrainWithIntegerKey
    {
        Task<int> GetVersion();
    }
}
