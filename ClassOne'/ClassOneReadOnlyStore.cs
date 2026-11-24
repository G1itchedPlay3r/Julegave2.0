using Microsoft.Data.Sqlite;

namespace ClassOne_;

public static class ClassOneDatabasePath
{
    public static string Get()
    {
        var configuredPath = Environment.GetEnvironmentVariable("CLASSONE_DATABASE_PATH");
        return string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassOne",
                "people.db")
            : Path.GetFullPath(configuredPath);
    }
}

public interface IClassOneReadOnlyStore
{
    Task<IReadOnlyList<PersonResponse>> GetPeopleAsync(CancellationToken cancellationToken);
    Task<PersonGiftsResponse?> GetPersonGiftsAsync(int personId, CancellationToken cancellationToken);
}

/// <summary>Represents a person in the read-only SQLite catalog.</summary>
public sealed record PersonResponse(int Id, string Name);

/// <summary>Represents a gift in the read-only SQLite catalog.</summary>
public sealed record GiftResponse(
    int Id,
    string Name,
    double Price,
    string Description,
    string? PriceRunnerUrl);

/// <summary>Represents a person and that person's gifts.</summary>
public sealed record PersonGiftsResponse(
    int Id,
    string Name,
    IReadOnlyList<GiftResponse> Gifts);

public sealed class ClassOneReadOnlyStore : IClassOneReadOnlyStore
{
    private readonly string _databasePath;
    private readonly string _connectionString;

    public ClassOneReadOnlyStore()
    {
        _databasePath = ClassOneDatabasePath.Get();

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
    }

    public async Task<IReadOnlyList<PersonResponse>> GetPeopleAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name FROM People ORDER BY Name;";

        var people = new List<PersonResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            people.Add(new PersonResponse(reader.GetInt32(0), reader.GetString(1)));
        }

        return people;
    }

    public async Task<PersonGiftsResponse?> GetPersonGiftsAsync(
        int personId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        await using var personCommand = connection.CreateCommand();
        personCommand.CommandText = "SELECT Id, Name FROM People WHERE Id = $id;";
        personCommand.Parameters.AddWithValue("$id", personId);

        PersonResponse person;
        await using (var personReader = await personCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (!await personReader.ReadAsync(cancellationToken))
            {
                return null;
            }

            person = new PersonResponse(
                personReader.GetInt32(0),
                personReader.GetString(1));
        }

        await using var giftsCommand = connection.CreateCommand();
        giftsCommand.CommandText = """
            SELECT Id, Name, Price, Description, PriceRunnerUrl
            FROM Gifts
            WHERE PersonId = $personId
            ORDER BY Name;
            """;
        giftsCommand.Parameters.AddWithValue("$personId", person.Id);

        var gifts = new List<GiftResponse>();
        await using var giftsReader = await giftsCommand.ExecuteReaderAsync(cancellationToken);
        while (await giftsReader.ReadAsync(cancellationToken))
        {
            gifts.Add(new GiftResponse(
                giftsReader.GetInt32(0),
                giftsReader.GetString(1),
                giftsReader.GetDouble(2),
                giftsReader.GetString(3),
                giftsReader.IsDBNull(4) ? null : giftsReader.GetString(4)));
        }

        return new PersonGiftsResponse(person.Id, person.Name, gifts);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_databasePath))
        {
            throw new FileNotFoundException(
                "The SQLite database created by the console application was not found.",
                _databasePath);
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
