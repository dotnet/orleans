using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Orleans.Transactions;
using TestExtensions;
using Xunit;

namespace Orleans.Transactions.Tests;

[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Transactions")]
[TestCategory("BVT"), TestCategory("Transactions")]
public sealed class TransactionInfoBoundaryTests
{
    [Fact]
    public void RecordException_RecordsAbortWhenExceptionCannotBeSerialized()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer<OrleansTransactionAbortedException>>();
        var transaction = new TransactionInfo();

        transaction.RecordException(new UnserializableException("unserializable failure"), serializer);

        var aborted = Assert.IsType<OrleansTransactionAbortedException>(transaction.MustAbort(serializer));
        Assert.Equal($"{typeof(UnserializableException)}: unserializable failure", aborted.Message);
    }

    [Fact]
    public void RecordException_PreservesFirstAbortWhenExceptionMessageThrows()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer<OrleansTransactionAbortedException>>();
        var transaction = new TransactionInfo(Guid.NewGuid(), default, default);

        transaction.RecordException(new ThrowingMessageException(), serializer);
        transaction.RecordException(new InvalidOperationException("later failure"), serializer);

        var aborted = Assert.IsType<OrleansTransactionAbortedException>(transaction.MustAbort(serializer));
        Assert.Equal(transaction.Id, aborted.TransactionId);
        Assert.Equal($"{typeof(ThrowingMessageException)}: <message unavailable>", aborted.Message);
    }

    private sealed class UnserializableException(string message) : Exception(message);

    private sealed class ThrowingMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("Message getter failed");
    }
}
