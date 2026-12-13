namespace MyCryptoProject.Server.Services
{
    public sealed class FragmentOptions
    {
        public int MaxPayloadBytes { get; set; } = 256 * 1024;

        // максимум фрагментов в одном сообщении (2048 x 256 КиБ = 512 МиБ)
        public int MaxFragmentsPerMessage { get; set; } = 2048;

        public int AckTimeoutMs { get; set; } = 30_000;

        public long MaxRequestBodyBytes => (long)MaxPayloadBytes * 4 / 3 + 8 * 1024;

        public long HubSendBufferBytes => (long)MaxPayloadBytes * 2 + 64 * 1024;

        public bool IsValid(out string error)
        {
            if (MaxPayloadBytes < 1 || MaxPayloadBytes > 16 * 1024 * 1024)
            { error = "Fragments:MaxPayloadBytes: от 1 байта до 16 МиБ."; return false; }
            if (MaxFragmentsPerMessage < 1 || MaxFragmentsPerMessage > 999_999)
            { error = "Fragments:MaxFragmentsPerMessage: от 1 до 999999."; return false; }
            if (AckTimeoutMs < 10)
            { error = "Fragments:AckTimeoutMs: не меньше 10."; return false; }
            error = null;
            return true;
        }
    }
}
