using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Contracts.Generations;

/// <summary>Đọc/ghi reconnect metadata qua protected stdin, không qua command line.</summary>
public static class GenerationReconnect
{
    private const int MaxBootstrapBytes = 64 * 1024;

    /// <summary>Serialize reconnect metadata và flush để Owner mới đọc được.</summary>
    public static async Task WriteAsync(Stream output, GenerationBootstrap bootstrap)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(bootstrap);
        if (!output.CanWrite) throw new ArgumentException("Reconnect stream must be writable.", nameof(output));
        await JsonSerializer.SerializeAsync(output, bootstrap);
        await output.FlushAsync();
    }

    /// <summary>Đọc giới hạn và validate identity/capability trước khi attach Keeper.</summary>
    public static async Task<GenerationBootstrap> ReadAsync(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("Reconnect stream must be readable.", nameof(input));
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var read = await input.ReadAsync(chunk);
                if (read == 0) break;
                if (buffer.Length + read > MaxBootstrapBytes)
                    throw new InvalidDataException("Keeper reconnect metadata is invalid.");
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            var bootstrap = await JsonSerializer.DeserializeAsync<GenerationBootstrap>(buffer)
                ?? throw new InvalidDataException("Keeper reconnect metadata is invalid.");
            Validate(bootstrap);
            return bootstrap;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException("Keeper reconnect metadata is invalid.", ex);
        }
    }

    private static void Validate(GenerationBootstrap bootstrap)
    {
        if (bootstrap.GenerationId == Guid.Empty
            || !bootstrap.PipeName.Contains(bootstrap.GenerationId.ToString("N"), StringComparison.Ordinal)
            || bootstrap.ProcessStartedUtcTicks <= 0)
        {
            throw new InvalidDataException("Keeper reconnect metadata is invalid.");
        }
        byte[] capability;
        try { capability = Convert.FromBase64String(bootstrap.Capability); }
        catch (FormatException ex) { throw new InvalidDataException("Keeper reconnect metadata is invalid.", ex); }
        if (capability.Length != 32) throw new InvalidDataException("Keeper reconnect metadata is invalid.");
    }
}
