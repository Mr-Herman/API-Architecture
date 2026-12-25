using EAP.Application.Transactions;

namespace EAP.Application.Interfaces;

public interface ITransactionLogWriter
{
    Task WriteAsync(TransactionLogEntry entry, CancellationToken cancellationToken);
}
