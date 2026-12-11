using System;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class FragmentationOptions
    {
        public int FragmentSize { get; set; } = 256 * 1024;

        public int MaxFragments { get; set; } = 2048;

        public int MaxIncompleteMessages { get; set; } = 8;

        public TimeSpan IncompleteTimeout { get; set; } = TimeSpan.FromHours(1);

        public int ClosedMemory { get; set; } = 1024;

        public long MaxMessageBytes => (long)FragmentSize * MaxFragments;

        public void Validate()
        {
            if (FragmentSize < 1 || FragmentSize > 16 * 1024 * 1024)
                throw new ArgumentOutOfRangeException(nameof(FragmentSize), "Размер фрагмента: от 1 байта до 16 МиБ.");
            if (MaxFragments < 1 || MaxFragments > 999_999)
                throw new ArgumentOutOfRangeException(nameof(MaxFragments), "Число фрагментов: от 1 до 999999.");
            if (MaxIncompleteMessages < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxIncompleteMessages));
            if (IncompleteTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(IncompleteTimeout));
            if (ClosedMemory < 0)
                throw new ArgumentOutOfRangeException(nameof(ClosedMemory));
        }
    }
}
