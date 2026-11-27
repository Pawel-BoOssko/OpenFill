// OpenFill - Metadata: wersja 0.1, data 2026-10-14 22:35
// OpenFill - Metadata: wersja 1.0, data 2026-11-27 21:00 (Etap 3: cienka nakladka na jedyny magazyn rekordow kont)
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OpenFill.Core.Agent;

/// <summary>
/// Etap 3: there is one store of account records (ImportedCredentialVault, read by the login tools and by openfill_credentials).
/// This class stays only as a thin overlay with the old name: Save writes a full record (source "created") to that store,
/// Delete removes it, and also removes an old "OpenFill/temporary/" entry written by versions before 1.69.
/// </summary>
public static class TemporaryCredentialVault
{
    private const uint Generic = 1;

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    /// <summary>Delete a record after it has been changed or when a test is finished.</summary>
    public static bool Delete(string service, string login)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(login)) return false;
        var removed = AccountRecordStore.Delete(service, login);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(service.Trim() + "\n" + login.Trim())));
        var legacy = CredDelete("OpenFill/temporary/" + id, Generic, 0);
        return removed || legacy;
    }

    /// <summary>Saves a newly generated password as a full account record in the single store.</summary>
    public static (bool Saved, string Message) Save(string service, string login, string password, string owner = "", string source = "created")
    {
        if (!OperatingSystem.IsWindows()) return (false, "Windows Credential Manager is unavailable");
        if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
            return (false, "Service, login and password are required");
        if (password.Length > 1000) return (false, "Password exceeds the vault limit");
        var record = new AccountRecord(service.Trim(), owner ?? "", login.Trim(), password, source, AccountRecord.NowUtc());
        var (saved, message) = AccountRecordStore.Save(record);
        return (saved, saved ? "Saved and verified in the OpenFill account store (Windows Credential Manager): " + message : message);
    }
}
