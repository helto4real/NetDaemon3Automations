using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NetDaemonApps;

// A single writer owns the poller, list and outgoing receipts for the configured group.
internal sealed record ShoppingState(long ChatId, List<ShoppingItem> Items,
    Dictionary<long, DateTimeOffset> Handled, List<string> Pending);

internal sealed class ShoppingListStore : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly FileStream _writerLock;
    private readonly byte[] _key;
    private readonly long _chatId;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public ShoppingListStore(string path, byte[] key, long chatId)
    {
        _key = key;
        _chatId = chatId;
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _writerLock = new FileStream(fullPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath, Pooling = false }.ToString());
        try
        {
            _connection.Open();
            using var create = _connection.CreateCommand();
            create.CommandText = "CREATE TABLE IF NOT EXISTS shopping (id INTEGER PRIMARY KEY CHECK(id = 1), state BLOB NOT NULL)";
            create.ExecuteNonQuery();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ShoppingState Read()
    {
        using var read = _connection.CreateCommand();
        read.CommandText = "SELECT state FROM shopping WHERE id = 1";
        if (read.ExecuteScalar() is not byte[] data)
            return new(_chatId, [], [], []);

        using var aes = new AesGcm(_key, TagSize);
        var plaintext = new byte[data.Length - NonceSize - TagSize];
        aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plaintext);
        var state = JsonSerializer.Deserialize<ShoppingState>(plaintext) ?? throw new InvalidDataException("Tom inköpsdata.");
        if (state.ChatId != _chatId)
            throw new InvalidDataException("Databasen tillhör en annan Telegram-grupp.");
        return state;
    }

    public void Save(ShoppingState state)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        var data = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = data.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plaintext, data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize));
        using var write = _connection.CreateCommand();
        write.CommandText = "INSERT OR REPLACE INTO shopping(id, state) VALUES (1, $state)";
        write.Parameters.AddWithValue("$state", data);
        write.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _connection.Dispose();
        _writerLock.Dispose();
    }
}
