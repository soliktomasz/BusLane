namespace BusLane.Tests.Services.Storage;

using BusLane.Models;
using BusLane.Services.Infrastructure;
using BusLane.Services.Storage;
using FluentAssertions;
using NSubstitute;

public class ConnectionStorageServiceTests : IDisposable
{
    private readonly IEncryptionService _encryptionService;
    private readonly ConnectionStorageService _sut;
    private readonly string _testDirectory;
    private readonly string _testStoragePath;

    public ConnectionStorageServiceTests()
    {
        _encryptionService = Substitute.For<IEncryptionService>();
        
        // Setup default encryption behavior - just add prefix for testing
        _encryptionService.Encrypt(Arg.Any<string>())
            .Returns(x => $"ENC:{x.Arg<string>()}");
        _encryptionService.Decrypt(Arg.Any<string>())
            .Returns(x =>
            {
                var input = x.Arg<string>();
                return input!.StartsWith("ENC:") ? input[4..] : input;
            });

        _testDirectory = Directory.CreateTempSubdirectory("BusLane-ConnectionStorageTests-").FullName;
        _testStoragePath = Path.Combine(_testDirectory, "connections.json");
        _sut = new ConnectionStorageService(_encryptionService, _testStoragePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_testDirectory, recursive: true); } catch { }
    }

    [Fact]
    public async Task SaveConnectionAsync_EncryptsConnectionString()
    {
        // Arrange
        var connection = CreateTestConnection();

        // Act
        await _sut.SaveConnectionAsync(connection);

        // Assert
        _encryptionService.Received(1).Encrypt(connection.ConnectionString);
    }

    [Fact]
    public async Task GetConnectionsAsync_DecryptsConnectionStrings()
    {
        // Arrange
        var connection = CreateTestConnection();
        await _sut.SaveConnectionAsync(connection);

        // Use a fresh instance to force loading from disk (simulates app restart)
        var freshService = new ConnectionStorageService(_encryptionService, _testStoragePath);

        // Act
        var connections = await freshService.GetConnectionsAsync();

        // Assert
        _encryptionService.Received().Decrypt(Arg.Any<string>());
        connections.Should().Contain(c => c.ConnectionString == connection.ConnectionString);
    }

    [Fact]
    public async Task SaveConnectionAsync_WithSameId_UpdatesExistingConnection()
    {
        // Arrange
        var connection1 = CreateTestConnection("conn1", "Original Name");
        var connection2 = CreateTestConnection("conn1", "Updated Name");

        // Act
        await _sut.SaveConnectionAsync(connection1);
        await _sut.SaveConnectionAsync(connection2);
        var connections = await _sut.GetConnectionsAsync();

        // Assert
        connections.Should().ContainSingle()
            .Which.Name.Should().Be("Updated Name");
    }

    [Fact]
    public async Task DeleteConnectionAsync_RemovesConnection()
    {
        // Arrange
        var connection = CreateTestConnection();
        await _sut.SaveConnectionAsync(connection);

        // Act
        await _sut.DeleteConnectionAsync(connection.Id);
        var connections = await _sut.GetConnectionsAsync();

        // Assert
        connections.Should().NotContain(c => c.Id == connection.Id);
    }

    [Fact]
    public async Task GetConnectionAsync_WithExistingId_ReturnsConnection()
    {
        // Arrange
        var connection = CreateTestConnection();
        await _sut.SaveConnectionAsync(connection);

        // Act
        var result = await _sut.GetConnectionAsync(connection.Id);

        // Assert
        result.Should().NotBeNull();
        result!.Id.Should().Be(connection.Id);
    }

    [Fact]
    public async Task GetConnectionAsync_WithNonExistentId_ReturnsNull()
    {
        // Act
        var result = await _sut.GetConnectionAsync("non-existent-id");

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task ClearAllConnectionsAsync_RemovesAllConnections()
    {
        // Arrange
        await _sut.SaveConnectionAsync(CreateTestConnection("conn1"));
        await _sut.SaveConnectionAsync(CreateTestConnection("conn2"));
        await _sut.SaveConnectionAsync(CreateTestConnection("conn3"));

        // Act
        await _sut.ClearAllConnectionsAsync();
        var connections = await _sut.GetConnectionsAsync();

        // Assert
        connections.Should().BeEmpty();
    }

    [Fact]
    public async Task GetConnectionsAsync_WithNoConnections_ReturnsEmptyCollection()
    {
        // Arrange
        await _sut.ClearAllConnectionsAsync();

        // Act
        var connections = await _sut.GetConnectionsAsync();

        // Assert
        connections.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveConnectionAsync_PreservesAllProperties()
    {
        // Arrange
        var connection = new SavedConnection
        {
            Id = "test-id",
            Name = "Test Connection",
            ConnectionString = "Endpoint=sb://test.servicebus.windows.net/",
            Type = ConnectionType.Queue,
            EntityName = "test-queue",
            CreatedAt = new DateTime(2026, 1, 1, 12, 0, 0),
            IsFavorite = true,
            Environment = ConnectionEnvironment.Production
        };

        // Act
        await _sut.SaveConnectionAsync(connection);
        var result = await _sut.GetConnectionAsync(connection.Id);

        // Assert
        result.Should().NotBeNull();
        result!.Name.Should().Be(connection.Name);
        result.Type.Should().Be(ConnectionType.Queue);
        result.EntityName.Should().Be("test-queue");
        result.IsFavorite.Should().BeTrue();
        result.Environment.Should().Be(ConnectionEnvironment.Production);
    }

    [Fact]
    public async Task SaveConnectionAsync_WhenCalledConcurrently_PreservesEveryConnection()
    {
        // Arrange
        var connections = Enumerable.Range(1, 40)
            .Select(index => CreateTestConnection($"conn-{index}", $"Connection {index}"))
            .ToList();

        // Act
        await Task.WhenAll(connections.Select(_sut.SaveConnectionAsync));
        var freshService = new ConnectionStorageService(_encryptionService, _testStoragePath);
        var persisted = await freshService.GetConnectionsAsync();

        // Assert
        persisted.Select(connection => connection.Id).Should().BeEquivalentTo(connections.Select(connection => connection.Id));
    }

    [Fact]
    public async Task GetConnectionsAsync_WithLegacyUnencryptedData_HandlesBackwardCompatibility()
    {
        // Arrange - Decryption returns unmodified string for unencrypted data
        _encryptionService.Decrypt(Arg.Any<string>())
            .Returns(x => x.Arg<string>()); // Returns input as-is (backward compat)

        var connection = CreateTestConnection();
        await _sut.SaveConnectionAsync(connection);

        // Act
        var connections = await _sut.GetConnectionsAsync();

        // Assert
        connections.Should().NotBeEmpty();
    }

    [Fact]
    public async Task SaveConnectionAsync_WhenAnotherConnectionCannotBeDecrypted_KeepsItOnDisk()
    {
        // Arrange - "lost" was encrypted with a key this machine no longer has
        var lost = CreateTestConnection(name: "Lost");
        await _sut.SaveConnectionAsync(lost);
        _encryptionService.Decrypt(Arg.Is<string>(s => s.Contains("Lost-secret")))
            .Returns((string?)null);
        await File.WriteAllTextAsync(
            _testStoragePath,
            (await File.ReadAllTextAsync(_testStoragePath)).Replace("abc123", "Lost-secret"));
        var restarted = new ConnectionStorageService(_encryptionService, _testStoragePath);

        // Act
        (await restarted.GetConnectionsAsync()).Should().BeEmpty();
        await restarted.SaveConnectionAsync(CreateTestConnection(name: "New"));

        // Assert
        var json = await File.ReadAllTextAsync(_testStoragePath);
        json.Should().Contain(lost.Id).And.Contain("Lost-secret").And.Contain("New");
    }

    [Fact]
    public async Task SaveConnectionAsync_WhenFileIsUnreadable_BacksItUpBeforeOverwriting()
    {
        // Arrange
        await File.WriteAllTextAsync(_testStoragePath, "{ not json");

        // Act
        await _sut.SaveConnectionAsync(CreateTestConnection());

        // Assert
        var backup = Directory.GetFiles(_testDirectory, "connections.json.*.bak").Should().ContainSingle().Subject;
        (await File.ReadAllTextAsync(backup)).Should().Be("{ not json");
    }

    private static SavedConnection CreateTestConnection(
        string? id = null,
        string name = "Test Connection")
    {
        return new SavedConnection
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Name = name,
            ConnectionString = "Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=Test;SharedAccessKey=abc123",
            Type = ConnectionType.Namespace,
            CreatedAt = DateTime.UtcNow,
            IsFavorite = false,
            Environment = ConnectionEnvironment.None
        };
    }

    private const string LegacyConnectionString =
        "Endpoint=sb://legacy.servicebus.windows.net/;SharedAccessKeyName=Test;SharedAccessKey=abc123";

    // Both were written by the older release with the key derived from "fixture-legacy-entropy"
    private const string LegacyCipherText =
        "ENC:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh/Co+vAGl9N/Vfm/FYfMvvLgOtg+2MUHDMuIv7fc5A7VRd/wLc1V1LB15rHq041GMMw95gjjZ69xfGr44Xa2eps/r0CDjB+IFokQ6dzqjVONyYaV0vZN0y9zMqyGTwOkW0=";
    private const string LegacyCipherTextOfOtherText =
        "ENC:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8eSCCKn0OI7xBrxuwrvp0U";

    private static string StoredJson(string id, string cipherText) =>
        $$"""[{"id":"{{id}}","name":"Prod","encryptedConnectionString":"{{cipherText}}","type":0}]""";

    private EncryptionService CreateRealEncryption() =>
        new(Path.Combine(_testDirectory, "encryption.key"), "fixture-legacy-entropy");

    [Fact]
    public async Task GetConnectionsAsync_WithTextFromOlderRelease_ReencryptsTheFile()
    {
        await File.WriteAllTextAsync(_testStoragePath, StoredJson("1", LegacyCipherText));

        (await new ConnectionStorageService(CreateRealEncryption(), _testStoragePath).GetConnectionsAsync())
            .Single().ConnectionString.Should().Be(LegacyConnectionString);

        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(_testStoragePath));
        json.RootElement[0].GetProperty("encryptedConnectionString").GetString().Should().StartWith("ENC:v2:");
        (await new ConnectionStorageService(CreateRealEncryption(), _testStoragePath).GetConnectionsAsync())
            .Single().ConnectionString.Should().Be(LegacyConnectionString);
    }

    [Fact]
    public async Task GetConnectionsAsync_WhenOldTextDecryptsToSomethingElse_KeepsTheOriginal()
    {
        // A wrong old key can pass the padding check and return wrong text
        await File.WriteAllTextAsync(_testStoragePath, StoredJson("1", LegacyCipherTextOfOtherText));
        var sut = new ConnectionStorageService(CreateRealEncryption(), _testStoragePath);

        (await sut.GetConnectionsAsync()).Should().BeEmpty();
        await sut.SaveConnectionAsync(CreateTestConnection());

        (await File.ReadAllTextAsync(_testStoragePath)).Should().Contain(LegacyCipherTextOfOtherText);
    }

    [Fact]
    public async Task GetConnectionsAsync_WhenFileChangesDuringReencryption_KeepsTheNewerFile()
    {
        // Arrange - another process saves while this one is decrypting
        await File.WriteAllTextAsync(_testStoragePath, StoredJson("1", "ENC:old"));
        _encryptionService.IsLegacyEncrypted("ENC:old").Returns(true);
        _encryptionService.Decrypt("ENC:old").Returns(_ =>
        {
            File.WriteAllText(_testStoragePath, StoredJson("2", "ENC:newer"));
            return LegacyConnectionString;
        });

        // Act
        await _sut.GetConnectionsAsync();

        // Assert
        (await File.ReadAllTextAsync(_testStoragePath)).Should().Contain("ENC:newer");
    }
}
