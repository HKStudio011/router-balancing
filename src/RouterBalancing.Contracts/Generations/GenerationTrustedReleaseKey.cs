namespace RouterBalancing.Contracts.Generations;

/// <summary>Root of trust của release packages, không nhận từ updater caller.</summary>
public static class GenerationTrustedReleaseKey
{
    /// <summary>Public key production; private key chỉ nằm trong CI secret.</summary>
    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEcI9ZZi0rhTQuTeJGbueLkI7wRmp5GO0WZYNxZy/43krgXMWB92VH+aNyixgq4lP6TTmiqU+03saoK2jygeBMnA==";
}
