using Microsoft.Data.Sqlite;

namespace ClassOne_;

public static class Program
{
    private static async Task Main(string[] args)
    {
        var monitorOnly = args.Contains("--monitor-only", StringComparer.OrdinalIgnoreCase);
        var webOnly = args.Contains("--web-only", StringComparer.OrdinalIgnoreCase);
        var consoleOnly = args.Contains("--console-only", StringComparer.OrdinalIgnoreCase);

        if ((monitorOnly ? 1 : 0) + (webOnly ? 1 : 0) + (consoleOnly ? 1 : 0) > 1)
        {
            throw new ArgumentException(
                "--monitor-only, --web-only, and --console-only cannot be combined.");
        }

        if (consoleOnly)
        {
            var consoleStore = new SqliteStore(ClassOneDatabasePath.Get());
            consoleStore.Initialize();
            await RunConsoleAsync(consoleStore);
            return;
        }

        if (monitorOnly)
        {
            var monitorStore = new SqliteStore(ClassOneDatabasePath.Get());
            monitorStore.Initialize();
            var monitorBuilder = Host.CreateApplicationBuilder();
            monitorBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
            RegisterPriceMonitor(monitorBuilder.Services, monitorStore);
            await monitorBuilder.Build().RunAsync();
            return;
        }

        var databasePath = ClassOneDatabasePath.Get();
        var store = new SqliteStore(databasePath);

        store.Initialize();

        var builder = WebApplication.CreateBuilder();
        var urls = builder.Configuration["urls"];
        builder.WebHost.UseUrls(
            string.IsNullOrWhiteSpace(urls) ? "http://0.0.0.0:80" : urls);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton<IClassOneReadOnlyStore, ClassOneReadOnlyStore>();
        builder.Services.AddProblemDetails();
        RegisterPriceMonitor(builder.Services, store);

        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapClassOneReadOnlyEndpoints();
        app.MapGet("/", () =>
            Results.File(Path.Combine(AppContext.BaseDirectory, "website.html"), "text/html"));

        if (webOnly)
        {
            await app.RunAsync();
            return;
        }

        await app.StartAsync();

        try
        {
            await RunConsoleAsync(store);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task RunConsoleAsync(SqliteStore store)
    {
        while (true)
        {
            Console.Write("Action (1=add person, 2=add gift, 3=remove gift, 0=exit): ");

            switch (Console.ReadLine())
            {
                case "1":
                    Console.Write("Person name: ");
                    if (!store.AddPerson(Console.ReadLine() ?? string.Empty))
                    {
                        Console.Error.WriteLine("Name is empty or already exists.");
                    }
                    break;

                case "2":
                    await AddGiftAsync(store);
                    break;

                case "3":
                    RemoveGift(store);
                    break;

                case "0":
                case null:
                    return;

                default:
                    Console.Error.WriteLine("Choose 1, 2, 3, or 0.");
                    break;
            }
        }
    }

    private static void RegisterPriceMonitor(
        IServiceCollection services,
        SqliteStore store)
    {
        services.AddHttpClient(nameof(APISearch), client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(APISearch.HttpUserAgent);
        });
        services.AddSingleton(store);
        services.AddHostedService<APISearch>();
    }

    private static async Task AddGiftAsync(SqliteStore store)
    {
        Console.Write("Product page URL (PriceRunner or retailer; leave blank for manual entry): ");
        var productPageUrl = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(productPageUrl))
        {
            productPageUrl = null;
        }

        Uri? productPageUri = null;
        if (!string.IsNullOrWhiteSpace(productPageUrl))
        {
            try
            {
                productPageUri = APISearch.ValidateUrl(productPageUrl);
            }
            catch (ArgumentException)
            {
                Console.Error.WriteLine("Enter a valid http(s) product page URL.");
                return;
            }
        }

        ProductPageOffer? offer = null;
        var lookupFailed = false;
        if (productPageUri is not null)
        {
            try
            {
                offer = await APISearch.FindBestOfferAsync(productPageUrl!);
            }
            catch (HttpRequestException exception)
                when (exception.StatusCode == System.Net.HttpStatusCode.Accepted)
            {
                lookupFailed = true;
                Console.Error.WriteLine(
                    "The server returned HTTP 202 instead of the product page; automatic lookup is unavailable from this server. Enter the gift details manually.");
            }
            catch (HttpRequestException)
            {
                lookupFailed = true;
                Console.Error.WriteLine(
                    "Could not retrieve the product page; enter the gift details manually.");
            }
            catch (System.Text.Json.JsonException)
            {
                lookupFailed = true;
                Console.Error.WriteLine(
                    "The product page contains invalid structured product data; enter the gift details manually.");
            }
            catch (OperationCanceledException)
            {
                lookupFailed = true;
                Console.Error.WriteLine(
                    "Product page lookup timed out; enter the gift details manually.");
            }
        }

        var giftName = offer?.Name;
        var price = 0f;
        var foundPrice = offer is not null && APISearch.TryParsePrice(offer.Price, out price);
        if (offer is null)
        {
            if (productPageUri is not null && !lookupFailed)
            {
                Console.Error.WriteLine(
                    "No priced offer or supported product metadata was found; enter the gift details manually.");
            }

            Console.Write("Gift name: ");
            giftName = Console.ReadLine();
        }

        if (!foundPrice)
        {
            Console.Write("Price: ");
            var priceInput = Console.ReadLine();
            if (!float.TryParse(priceInput, out price) || !float.IsFinite(price))
            {
                Console.Error.WriteLine("Enter a valid price.");
                return;
            }
        }

        Console.Write("Person name: ");
        var personName = Console.ReadLine() ?? string.Empty;
        Console.Write("Description: ");
        var description = Console.ReadLine() ?? string.Empty;

        string? manualGiftUrl = null;
        if (offer is null)
        {
            Console.Write("Gift link URL (leave blank to use the product page above, if any): ");
            var linkInput = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(linkInput))
            {
                try
                {
                    manualGiftUrl = APISearch.ValidateUrl(linkInput).ToString();
                }
                catch (ArgumentException)
                {
                    Console.Error.WriteLine("Enter a valid http(s) gift link URL.");
                    return;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(personName) || string.IsNullOrWhiteSpace(giftName))
        {
            Console.Error.WriteLine("Enter a person and a gift name.");
            return;
        }

        var storedUrl = offer?.Url ?? manualGiftUrl ?? productPageUrl;
        if (!store.AddGift(personName, giftName, price, description, storedUrl, productPageUrl))
        {
            Console.Error.WriteLine("Person not found.");
        }
    }

    private static void RemoveGift(SqliteStore store)
    {
        Console.Write("Person name: ");
        var personName = Console.ReadLine() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(personName))
        {
            Console.Error.WriteLine("Enter a person's name.");
            return;
        }

        var gifts = store.GetPersonGiftsForRemoval(personName);
        if (gifts is null)
        {
            Console.Error.WriteLine("Person not found.");
            return;
        }

        if (gifts.Count == 0)
        {
            Console.Error.WriteLine("That person has no gifts to remove.");
            return;
        }

        foreach (var gift in gifts)
        {
            Console.WriteLine($"{gift.Id}: {gift.Name}");
        }

        Console.Write("Gift ID to remove: ");
        if (!int.TryParse(Console.ReadLine(), out var giftId) ||
            giftId <= 0 ||
            !store.RemoveGift(personName, giftId))
        {
            Console.Error.WriteLine("That gift ID was not found for this person.");
        }
    }
}

public sealed class SqliteStore
{
    private readonly string _connectionString;

    public SqliteStore(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true
        }.ToString();
    }

    public void Initialize()
    {
        var databasePath = new SqliteConnectionStringBuilder(_connectionString).DataSource;
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS People (
                Id INTEGER PRIMARY KEY,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE IF NOT EXISTS Gifts (
                Id INTEGER PRIMARY KEY,
                PersonId INTEGER NOT NULL,
                Name TEXT NOT NULL,
                Price REAL NOT NULL,
                Description TEXT NOT NULL,
                PriceRunnerUrl TEXT,
                PriceRunnerPageUrl TEXT,
                FOREIGN KEY (PersonId) REFERENCES People (Id) ON DELETE CASCADE
            );
            """;
        command.ExecuteNonQuery();

        using var columnsCommand = connection.CreateCommand();
        columnsCommand.CommandText = "PRAGMA table_info(Gifts);";
        var hasPriceRunnerUrl = false;
        var hasPriceRunnerPageUrl = false;
        using (var reader = columnsCommand.ExecuteReader())
        {
            while (reader.Read())
            {
                var columnName = reader.GetString(1);
                if (columnName.Equals("PriceRunnerUrl", StringComparison.OrdinalIgnoreCase))
                {
                    hasPriceRunnerUrl = true;
                }
                else if (columnName.Equals("PriceRunnerPageUrl", StringComparison.OrdinalIgnoreCase))
                {
                    hasPriceRunnerPageUrl = true;
                }
            }
        }

        if (!hasPriceRunnerUrl)
        {
            using var alterCommand = connection.CreateCommand();
            alterCommand.CommandText = "ALTER TABLE Gifts ADD COLUMN PriceRunnerUrl TEXT;";
            alterCommand.ExecuteNonQuery();
        }

        if (!hasPriceRunnerPageUrl)
        {
            using var alterCommand = connection.CreateCommand();
            alterCommand.CommandText = "ALTER TABLE Gifts ADD COLUMN PriceRunnerPageUrl TEXT;";
            alterCommand.ExecuteNonQuery();
        }
    }

    public bool AddPerson(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return false;
        }

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO People (Name) VALUES ($name);";
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteNonQuery() == 1;
    }

    public void ShowPeople()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT People.Name, Gifts.Name, Gifts.Price, Gifts.Description
            FROM People
            LEFT JOIN Gifts ON Gifts.PersonId = People.Id
            ORDER BY People.Name, Gifts.Name;
            """;

        using var reader = command.ExecuteReader();
        string? currentPerson = null;
        while (reader.Read())
        {
            var personName = reader.GetString(0);
            if (personName != currentPerson)
            {
                Console.WriteLine($"- {personName}");
                currentPerson = personName;
            }

            if (!reader.IsDBNull(1))
            {
                Console.WriteLine(
                    $"  Gift: {reader.GetString(1)} | Price: {reader.GetFloat(2):0.00} | Description: {reader.GetString(3)}");
            }
        }

        if (currentPerson is null)
        {
            Console.WriteLine("No people have been added yet.");
        }
    }

    public bool AddGift(
        string personName,
        string giftName,
        float price,
        string description,
        string? priceRunnerUrl = null,
        string? priceRunnerPageUrl = null)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var findPerson = connection.CreateCommand();
        findPerson.CommandText = "SELECT Id FROM People WHERE Name = $name;";
        findPerson.Parameters.AddWithValue("$name", personName.Trim());
        var personId = findPerson.ExecuteScalar();
        if (personId is null)
        {
            return false;
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Gifts (
                PersonId, Name, Price, Description, PriceRunnerUrl, PriceRunnerPageUrl)
            VALUES (
                $personId, $name, $price, $description, $priceRunnerUrl, $priceRunnerPageUrl);
            """;
        command.Parameters.AddWithValue("$personId", (long)personId);
        command.Parameters.AddWithValue("$name", giftName.Trim());
        command.Parameters.AddWithValue("$price", price);
        command.Parameters.AddWithValue("$description", description.Trim());
        command.Parameters.AddWithValue("$priceRunnerUrl", (object?)priceRunnerUrl ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$priceRunnerPageUrl",
            (object?)priceRunnerPageUrl ?? DBNull.Value);
        command.ExecuteNonQuery();
        return true;
    }

    public IReadOnlyList<GiftRemovalOption>? GetPersonGiftsForRemoval(string personName)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT People.Id, Gifts.Id, Gifts.Name
            FROM People
            LEFT JOIN Gifts ON Gifts.PersonId = People.Id
            WHERE People.Name = $name
            ORDER BY Gifts.Name, Gifts.Id;
            """;
        command.Parameters.AddWithValue("$name", personName.Trim());

        var gifts = new List<GiftRemovalOption>();
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        do
        {
            if (!reader.IsDBNull(1))
            {
                gifts.Add(new GiftRemovalOption(reader.GetInt32(1), reader.GetString(2)));
            }
        }
        while (reader.Read());

        return gifts;
    }

    public bool RemoveGift(string personName, int giftId)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM Gifts
            WHERE Id = $giftId
                AND PersonId = (SELECT Id FROM People WHERE Name = $personName);
            """;
        command.Parameters.AddWithValue("$giftId", giftId);
        command.Parameters.AddWithValue("$personName", personName.Trim());
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<MonitoredProduct> GetMonitoredProducts()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Name, Price, PriceRunnerPageUrl
            FROM Gifts
            WHERE PriceRunnerPageUrl IS NOT NULL
            ORDER BY Id;
            """;

        var gifts = new List<MonitoredProduct>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            gifts.Add(new MonitoredProduct(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetFloat(2),
                reader.GetString(3)));
        }

        return gifts;
    }

    public void UpdateMonitoredProduct(int giftId, float price, string offerUrl)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Gifts
            SET Price = $price, PriceRunnerUrl = $url
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$price", price);
        command.Parameters.AddWithValue("$url", offerUrl);
        command.Parameters.AddWithValue("$id", giftId);
        command.ExecuteNonQuery();
    }

    public sealed record GiftRemovalOption(int Id, string Name);

    public class Person
{
    public string Name { get; set; }
    public List<GiftInformation> Gifts { get; set; }

    public Person(string name)
    {
        this.Name = name;
        this.Gifts = new List<GiftInformation>();
    }
}

    public class GiftInformation
{
    public string GiftName { get; set; }
    public float GiftPrice { get; set; }
    public string GiftDescription { get; set; }

    public GiftInformation( string name, float price, string description)
    {
        this.GiftName = name;
        this.GiftPrice = price;
        this.GiftDescription = description;
    }
}
}
