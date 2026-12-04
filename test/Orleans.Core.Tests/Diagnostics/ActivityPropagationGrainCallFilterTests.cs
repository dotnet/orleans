using System.Diagnostics;
using System.Threading.Tasks;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization.Invocation;
using TestExtensions;
using Xunit;

namespace UnitTests.Diagnostics;

[TestSuite("BVT")]
[TestProvider("None")]
public class ActivityPropagationGrainCallFilterTests
{
    [Fact, TestCategory("BVT")]
    public async Task Process_ActivityWithAllData_RecordsRpcTags()
    {
        var context = CreateContext();
        using var activity = new Activity("test") { IsAllDataRequested = true }.Start();

        await TestFilter.RunProcess(context, activity);

        Assert.Equal("orleans", activity.GetTagItem("rpc.system.name"));
        Assert.Equal("UnitTests.ITestGrain", activity.GetTagItem("orleans.rpc.service"));
        Assert.Equal("UnitTests.ITestGrain/DoWork", activity.GetTagItem("rpc.method"));
        Assert.Equal(context.TargetId.ToString(), activity.GetTagItem("orleans.rpc.target_id"));
    }

    [Fact, TestCategory("BVT")]
    public async Task Process_ActivityWithoutAllData_RecordsNoTags()
    {
        var context = CreateContext();
        using var activity = new Activity("test") { IsAllDataRequested = false }.Start();

        await TestFilter.RunProcess(context, activity);

        Assert.Empty(activity.TagObjects);
    }

    private static IGrainCallContext CreateContext()
    {
        var request = Substitute.For<IInvokable>();
        request.GetActivityName().Returns("UnitTests.ITestGrain/DoWork");

        var context = Substitute.For<IGrainCallContext>();
        context.Request.Returns(request);
        context.InterfaceName.Returns("UnitTests.ITestGrain");
        context.MethodName.Returns("DoWork");
        context.TargetId.Returns(GrainId.Create("test", "1"));
        context.Invoke().Returns(Task.CompletedTask);
        return context;
    }

    private sealed class TestFilter : ActivityPropagationGrainCallFilter
    {
        public static Task RunProcess(IGrainCallContext context, Activity activity) => Process(context, activity);
    }
}
