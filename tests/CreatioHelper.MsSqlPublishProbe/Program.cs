using System.Data.Common;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Infrastructure.Services;
using CreatioHelper.Infrastructure.Services.Database;
using CreatioHelper.Infrastructure.Services.Database.Products;
using Microsoft.Data.SqlClient;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: CreatioHelper.MsSqlPublishProbe <site path> [expected product]");
    return 2;
}
var site = args[0];
Console.WriteLine($"Runtime COM interop: {AppContext.TryGetSwitch("System.Runtime.InteropServices.BuiltInComInterop.IsSupported", out var comEnabled) && comEnabled}");
var secrets = new List<string>();
var phase = "read connection settings";
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var editor = new ConnectionStringsEditor();
    var settings = editor.Read(site);
    var raw = settings.RawEntries["db"];
    secrets.Add(raw);
    var parsed = new DbConnectionStringBuilder { ConnectionString = raw };
    foreach (string key in parsed.Keys)
        if (new[] { "password", "pwd", "user id", "uid", "username" }.Contains(key.ToLowerInvariant())
            && parsed[key] is string secret && secret.Length > 0)
            secrets.Add(secret);
    Console.WriteLine($"Database type: {settings.DbType}");
    phase = "normalize connection string";
    var normalized = MsSqlConnectionStrings.Normalize(raw);
    phase = "open MSSQL connection";
    await using (var connection = new SqlConnection(normalized))
    {
        await connection.OpenAsync(deadline.Token);
        phase = "SELECT 1";
        await using var command = new SqlCommand("SELECT 1", connection);
        if (!Equals(1, await command.ExecuteScalarAsync(deadline.Token)))
            throw new InvalidOperationException("SELECT 1 returned an unexpected result.");
        Console.WriteLine("SELECT 1: PASS");
    }
    phase = "read product through the application's reader";
    var reader = new CreatioProductReader(editor, new ICreatioProductRepository[] { new MsSqlCreatioProductRepository() });
    var product = await reader.ReadForSiteAsync(site, deadline.Token);
    if (string.IsNullOrWhiteSpace(product.Product))
        throw new InvalidOperationException("Product name is empty.");
    if (args.Length > 1 && !string.Equals(product.Product, args[1], StringComparison.Ordinal))
        throw new InvalidOperationException("Product name does not match the expected product.");
    Console.WriteLine($"Product: {product.Product}; Version: {product.ConfigurationVersion}; Culture: {product.PrimaryCulture}");
    Console.WriteLine("Product query: PASS");
    return 0;
}
catch (Exception error)
{
    var message = error.ToString();
    foreach (var secret in secrets.OrderByDescending(s => s.Length))
        message = message.Replace(secret, "<REDACTED>", StringComparison.Ordinal);
    Console.WriteLine($"FAIL at {phase}: {message}");
    return 1;
}
