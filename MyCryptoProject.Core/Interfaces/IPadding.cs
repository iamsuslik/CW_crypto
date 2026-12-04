namespace MyCryptoProject.Core.Interfaces
{
    public interface IPadding
    {
        byte[] AddPadding(byte[] data, int blockSize);
        byte[] RemovePadding(byte[] data);
    }
}
