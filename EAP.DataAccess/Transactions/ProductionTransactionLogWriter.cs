using System.Data;
using EAP.Application.Interfaces;
using EAP.Application.Transactions;
using EAP.DataAccess.Database;
using Oracle.ManagedDataAccess.Client;

namespace EAP.DataAccess.Transactions;

public sealed class ProductionTransactionLogWriter : ITransactionLogWriter
{
    private const string DatabaseName = "DgFisOracle";
    private const int MaximumMessageLength = 4000;

    private readonly IDbConnectionFactory _connectionFactory;

    public ProductionTransactionLogWriter(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task WriteAsync(TransactionLogEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await using var connection = await _connectionFactory.OpenConnectionAsync(DatabaseName, cancellationToken);

        if (connection is not OracleConnection oracleConnection)
        {
            throw new InvalidOperationException($"Database connection '{DatabaseName}' must use the Oracle provider.");
        }

        await using var transaction = await oracleConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            await using var command = oracleConnection.CreateCommand();
            command.BindByName = true;
            command.Transaction = (OracleTransaction)transaction;
            command.CommandTimeout = _connectionFactory.GetCommandTimeoutSeconds(DatabaseName);
            command.CommandText = @"
                MERGE INTO PRODUCTION_TRANSACTION target
                USING (SELECT :TransactionId AS TRANSACTION_ID FROM DUAL) source
                ON (target.TRANSACTION_ID = source.TRANSACTION_ID)
                WHEN MATCHED THEN
                    UPDATE SET
                        target.TRANSACTION_DATE = :TransactionTime,
                        target.API_NAME = :ApiName,
                        target.REQUEST_URL = :RequestUrl,
                        target.REQUEST_METHOD = :RequestMethod,
                        target.REQUEST_JSON = :RequestJson,
                        target.RESPONSE_JSON = :ResponseJson,
                        target.STATUS = :Status,
                        target.MESSAGE = :Message,
                        target.START_TIME = :StartTime,
                        target.END_TIME = :EndTime,
                        target.DURATION_MS = :DurationMilliseconds,
                        target.UPDATE_USER = :OperatorId,
                        target.UPDATE_TIME = SYSDATE
                WHEN NOT MATCHED THEN
                    INSERT (
                        TRANSACTION_ID, TRANSACTION_DATE, API_NAME, REQUEST_URL,
                        REQUEST_METHOD, REQUEST_JSON, RESPONSE_JSON, STATUS, MESSAGE,
                        START_TIME, END_TIME, DURATION_MS, CREATE_TIME, CREATE_USER,
                        UPDATE_USER, UPDATE_TIME)
                    VALUES (
                        :TransactionId, :TransactionTime, :ApiName, :RequestUrl,
                        :RequestMethod, :RequestJson, :ResponseJson, :Status, :Message,
                        :StartTime, :EndTime, :DurationMilliseconds, SYSDATE, :OperatorId,
                        :OperatorId, SYSDATE)
                ";

            AddVarcharParameter(command, "TransactionId", entry.TransactionId, 100);
            AddDateParameter(command, "TransactionTime", entry.TransactionTime);
            AddVarcharParameter(command, "ApiName", entry.ApiName, 100);
            AddVarcharParameter(command, "RequestUrl", entry.RequestUrl, 2000);
            AddVarcharParameter(command, "RequestMethod", entry.RequestMethod, 20);
            AddClobParameter(command, "RequestJson", entry.RequestJson);
            AddClobParameter(command, "ResponseJson", entry.ResponseJson);
            AddNumberParameter(command, "Status", entry.Status);
            AddVarcharParameter(command, "Message", Truncate(entry.Message, MaximumMessageLength), MaximumMessageLength);
            AddDateParameter(command, "StartTime", entry.StartTime);
            AddDateParameter(command, "EndTime", entry.EndTime);
            AddNumberParameter(command, "DurationMilliseconds", entry.DurationMilliseconds);
            AddVarcharParameter(command, "OperatorId", entry.OperatorId, 100);

            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static void AddVarcharParameter(OracleCommand command, string name, string? value, int size)
    {
        var parameter = command.Parameters.Add(name, OracleDbType.Varchar2, size);
        parameter.Value = string.IsNullOrEmpty(value) ? DBNull.Value : value;
    }

    private static void AddClobParameter(OracleCommand command, string name, string? value)
    {
        var parameter = command.Parameters.Add(name, OracleDbType.Clob);
        parameter.Value = string.IsNullOrEmpty(value) ? DBNull.Value : value;
    }

    private static void AddDateParameter(OracleCommand command, string name, DateTime value)
    {
        var parameter = command.Parameters.Add(name, OracleDbType.Date);
        parameter.Value = value;
    }

    private static void AddNumberParameter(OracleCommand command, string name, object value)
    {
        var parameter = command.Parameters.Add(name, OracleDbType.Int64);
        parameter.Value = value;
    }

    private static string Truncate(string value, int maximumLength)
    {
        return value.Length <= maximumLength
            ? value
            : value[..maximumLength];
    }
}
