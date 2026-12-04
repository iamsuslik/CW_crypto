using MyCryptoProject.Core.Interfaces;

namespace MyCryptoProject.Core.Modes
{
    public interface ICipherMode
    {
        byte[] Encrypt(byte[] data, byte[] iv, ISymmetricCipher cipher);
        byte[] Decrypt(byte[] data, byte[] iv, ISymmetricCipher cipher);
    }
}
