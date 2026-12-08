using PCSC.Iso7816;

namespace SecureElementReader.Interfaces
{
    public interface IApduCommandService
    {
        CommandApdu SelectPKIApp();
        CommandApdu SelectLegacyPKIApp();
        CommandApdu SelectSEApp();
        CommandApdu GetSECert();
        CommandApdu GetSEVersion();
        CommandApdu GetPKICert();
        CommandApdu VerifyPkiPin(byte[] pin);
        CommandApdu VerifySEPin(byte[] pin);
        CommandApdu AmountStatus();
        CommandApdu GetExportInternalData();
        CommandApdu SECommand(byte[] seCommand);
        CommandApdu FinishAudit(byte[] proofOfAudit);
    }
}
