using System.Security.Cryptography;
using System.Text;

namespace birdy.Core;

public static class DvripHash
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>The short password hash of the DVRIP login. It is weak, but the camera accepts nothing else.</summary>
    public static string Compute(string password)
    {
        var md5 = MD5.HashData(Encoding.UTF8.GetBytes(password));
        var result = new char[8];

        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Alphabet[(md5[2 * i] + md5[2 * i + 1]) % Alphabet.Length];
        }

        return new string(result);
    }
}
