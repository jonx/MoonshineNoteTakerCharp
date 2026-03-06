namespace MoonshineNoteTaker.Transcription;

/// <summary>
/// BPE tokenizer for Moonshine Voice models.
/// Binary format: sequential entries of (1-byte length, UTF-8 string).
/// Token ID = positional index (0, 1, 2, ...).
/// Token 0 = &lt;unk&gt;, Token 1 = &lt;s&gt; (SOT), Token 2 = &lt;/s&gt; (EOS).
/// Total: 32768 tokens.
///
/// NOTE: Only used by the deprecated <see cref="MoonshineOnnxTranscriber"/>.
/// The native library (NativeMoonshineTranscriber) handles tokenization internally.
/// Kept as reference only.
/// </summary>
public sealed class BpeTokenizer
{
    private readonly string[] _idToToken;

    public int SotTokenId { get; }
    public int EosTokenId { get; }
    public int VocabSize => _idToToken.Length;

    private BpeTokenizer(string[] tokens, int sotId, int eosId)
    {
        _idToToken = tokens;
        SotTokenId = sotId;
        EosTokenId = eosId;
    }

    public static BpeTokenizer Load(string path)
    {
        if (!File.Exists(path))
            return new BpeTokenizer([], 1, 2);

        var data = File.ReadAllBytes(path);
        var tokens = new List<string>();
        int pos = 0;

        while (pos < data.Length)
        {
            int length = data[pos];
            pos++;

            if (pos + length > data.Length)
                break;

            var tokenStr = System.Text.Encoding.UTF8.GetString(data, pos, length);
            tokens.Add(tokenStr);
            pos += length;
        }

        // Find special token IDs by content
        int sotId = 1; // <s> is at index 1
        int eosId = 2; // </s> is at index 2
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] == "<s>") sotId = i;
            else if (tokens[i] == "</s>") eosId = i;
        }

        return new BpeTokenizer(tokens.ToArray(), sotId, eosId);
    }

    public string Decode(IReadOnlyList<int> tokenIds)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var id in tokenIds)
        {
            if (id >= 0 && id < _idToToken.Length)
            {
                var token = _idToToken[id];
                // Skip special tokens in output
                if (token is "<unk>" or "<s>" or "</s>")
                    continue;
                sb.Append(token);
            }
        }
        return sb.ToString();
    }

    public string? GetToken(int id)
    {
        if (id >= 0 && id < _idToToken.Length)
            return _idToToken[id];
        return null;
    }
}
