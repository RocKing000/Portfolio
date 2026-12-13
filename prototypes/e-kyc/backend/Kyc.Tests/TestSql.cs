namespace Kyc.Tests;

/// <summary>
/// The SQL Server instance the throw-away test databases are created on. Set KYC_TEST_SQL_SERVER to run the suite on an
/// instance that holds no other database, for example a LocalDB instance created only for the run.
/// </summary>
public static class TestSql
{
    public static string Server => Environment.GetEnvironmentVariable("KYC_TEST_SQL_SERVER") is { Length: > 0 } server
        ? server : @"(localdb)\MSSQLLocalDB";
}
