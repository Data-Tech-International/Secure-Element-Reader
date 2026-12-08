using Avalonia.Controls;
using BerTlv;
using ICSharpCode.SharpZipLib.Zip.Compression;
using Microsoft.Extensions.Logging;
using PCSC;
using PCSC.Iso7816;
using SecureElementReader.Interfaces;
using SecureElementReader.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using TaxCore.Libraries.Certificates;

namespace SecureElementReader.Services
{
    public class CardReaderService : ICardReaderService
    {
        private readonly IApduCommandService _apduCommandService;
        private readonly ILogger _logger;
        private IsoReader _reader;
        private ISCardReader? _cardReader;
        private readonly IContextFactory _contextFactory;

        public CardReaderService(IApduCommandService apduCommandService, ILogger logger, IContextFactory contextFactory)
        {
            _apduCommandService = apduCommandService;
            _logger = logger;
            _contextFactory = contextFactory;

        }

        public VerifyPinModel VerifyPin(string pin)
        {
            return InTransaction(() =>
            {
                var verifyPinModel = new VerifyPinModel();

                CheckPkiPin(pin, _reader, verifyPinModel);
                CheckSePin(pin, _reader, verifyPinModel);

                return verifyPinModel;
            });
        }

        private VerifyPinModel CheckPkiPin(string pin, IIsoReader reader, VerifyPinModel returnModel)
        {
            var response = SelectPkiApplet(reader);
            if (response.SW1 == 0x90)
            {
                response = reader.Transmit(_apduCommandService.VerifyPkiPin(StringToByteArray(ToHax(pin))));
                if (response.SW1 == 0x90)
                {
                    returnModel.PkiPinSuccess = true;
                }
                else if (response.SW1 == 0x69 && response.SW2 == 0x83)
                {
                    returnModel.PkiAppletLocked = true;
                }
                else if (response.SW1 == 0x63)
                {
                    returnModel.PkiTrysLeft = response.SW2;
                }
                else
                {
                    returnModel.PkiPinSuccess = false;
                }
            }
            else
            {
                App.Current.TryFindResource("SelectPkiError", out var selectPkiError);
                returnModel.ErrorList.Add($"{selectPkiError}: {response.SW1} {response.SW2}");
            }

            return returnModel;
        }

        private VerifyPinModel CheckSePin(string pin, IIsoReader reader, VerifyPinModel returnModel)
        {
            var response = SelectApplet(reader, _apduCommandService.SelectSEApp());
            if (response.SW1 == 0x90)
            {
                response = reader.Transmit(_apduCommandService.VerifySEPin(ConvertPinToByteArray(pin)));
                if (response.SW1 == 0x90)
                {
                    returnModel.SePinSuccess = true;
                }
                else if (response.SW1 == 0x63 && response.SW2 == 0x10)
                {
                    returnModel.SeAppletLocked = true;
                }
                else
                {
                    returnModel.SePinSuccess = false;
                }
            }
            else
            {
                App.Current.TryFindResource("SelectSeError", out var selectSeError);
                returnModel.ErrorList.Add($"{selectSeError}: {response.SW1} {response.SW2}");
            }

            return returnModel;
        }

        public CertDetailsModel GetCertDetails()
        {
            return InTransaction(() =>
            {
                var certDetailsModel = new CertDetailsModel();

                GetPkiDetails(_reader, certDetailsModel);
                GetSeDetails(_reader, certDetailsModel);

                return certDetailsModel;
            });
        }

        /// <summary>
        /// Selects the PKI applet by its current AID (SE 3.1.1+), then by the legacy AID for older cards.
        /// Newer cards answer the legacy AID only while the PKI applet is already selected, which is why
        /// selecting it alone failed with 6A82 or 6E00 depending on what was selected before.
        /// </summary>
        private Response SelectPkiApplet(IIsoReader reader)
        {
            var response = SelectApplet(reader, _apduCommandService.SelectPKIApp());
            return response.StatusWord == 0x9000
                ? response
                : SelectApplet(reader, _apduCommandService.SelectLegacyPKIApp());
        }

        /// <summary>
        /// Runs a command sequence inside a PC/SC transaction, so another process (for example the
        /// Windows smart card minidriver probing a newly inserted card) cannot select a different
        /// applet between our SELECT and the commands that follow it.
        /// </summary>
        private T InTransaction<T>(Func<T> action)
        {
            var cardReader = _cardReader;
            if (cardReader == null)
            {
                return action();
            }

            var error = cardReader.BeginTransaction();
            if (error != SCardError.Success)
            {
                _logger.LogWarning($"Could not begin card transaction: {error}");
                return action();
            }

            try
            {
                return action();
            }
            finally
            {
                cardReader.EndTransaction(SCardReaderDisposition.Leave);
            }
        }

        /// <summary>
        /// Sends a SELECT and logs a failed answer with the AID, so card state problems show up in the log.
        /// </summary>
        private Response SelectApplet(IIsoReader reader, CommandApdu select)
        {
            var response = reader.Transmit(select);
            if (response.StatusWord != 0x9000)
            {
                _logger.LogWarning($"SELECT {BitConverter.ToString(select.Data ?? Array.Empty<byte>())} failed with SW {response.StatusWord:X4}");
            }

            return response;
        }

        private CertDetailsModel GetSeDetails(IIsoReader reader, CertDetailsModel model)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(reader.ReaderName))
                {
                    App.Current.TryFindResource("PleaseInsertCard", out var pleaseInsertCard);
                    model.ErrorCodes.Add($"{pleaseInsertCard}");
                    return model;
                }

                var response = SelectApplet(reader, _apduCommandService.SelectSEApp());
                if (response.SW1 == 0x90)
                {
                    model.SeVersion = ReadSeVersion(reader);
                    response = reader.Transmit(_apduCommandService.GetSECert());
                    if (response.SW1 == 0x90)
                    {
                        var crt = response.GetData();
                        var c = new Certificate(crt);

                        if (!model.ReadPkiSuccess)
                        {
                            PopulateModel(c, model);
                        }
                        else
                        {
                            model.CertificateType += " " + c.CertificateType.ToString();
                        }
                        model.SeVerify = c.Verify();
                        VerifyChain(c, model, false);
                        model.SeReadSuccess = true;
                    }
                    else
                    {
                        App.Current.TryFindResource("GetSeCertError", out var getSeCertError);
                        model.ErrorCodes.Add($"{getSeCertError}: {response.SW1} {response.SW2}");
                    }
                }
                else
                {
                    App.Current.TryFindResource("SelectSeError", out var selectSeError);
                    model.ErrorCodes.Add($"{selectSeError}: {response.SW1} {response.SW2}");
                }
            }
            catch (Exception ex)
            {
                App.Current.TryFindResource("SeCertDetailsError", out var seCertDetailsError);
                model.ErrorCodes.Add($"{seCertDetailsError}: {ex.Message}");
                _logger.LogError($"Failed to read SE data with error: {ex}");
            }

            return model;
        }

        private string ReadSeVersion(IIsoReader reader)
        {
            try
            {
                var response = reader.Transmit(_apduCommandService.GetSEVersion());
                if (response.StatusWord == 0x9000)
                {
                    return ParseSeVersion(response.GetData()) ?? "N/A";
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Failed to read SE version with error: {ex}");
            }

            return "N/A";
        }

        /// <summary>
        /// Parses the Get Secure Element Version response: three big-endian uint32 values (major, minor, patch).
        /// </summary>
        public static string? ParseSeVersion(byte[]? data)
        {
            if (data == null || data.Length != 12)
            {
                return null;
            }

            uint Segment(int offset) => (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);

            return $"{Segment(0)}.{Segment(4)}.{Segment(8)}";
        }

        private CertDetailsModel GetPkiDetails(IIsoReader reader, CertDetailsModel model)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(reader.ReaderName))
                {
                    return model;
                }

                var response = SelectPkiApplet(reader);
                if (response.StatusWord == 0x9000)
                {
                    response = reader.Transmit(_apduCommandService.GetPKICert());
                    if (response.SW1 == 0x90)
                    {
                        System.Threading.Thread.Sleep(200);
                        var crt = response.GetData();
                        ICollection<Tlv> tlvs = Tlv.ParseTlv(crt);
                        foreach (var item in tlvs)
                        {
                            var copyOfRange = item.Value.Skip(4);
                            try
                            {
                                var decc = DecompressZLIB(copyOfRange.ToArray());
                                var cert = new Certificate(decc);

                                PopulateModel(cert, model);
                                model.ReadPkiSuccess = true;
                                model.PkiVerified = cert.Verify();
                                VerifyChain(cert, model, true);

                                break;
                            }
                            catch (Exception ignored)
                            {
                            }
                        }
                    }
                    else
                    {
                        App.Current.TryFindResource("GetPkiCertError", out var getPkiCertError);
                        model.ErrorCodes.Add($"{getPkiCertError}: {response.SW1} {response.SW2}");
                    }
                }
                else
                {
                    App.Current.TryFindResource("SelectPkiError", out var selectPkiError);
                    model.ErrorCodes.Add($"{selectPkiError}: {response.SW1} {response.SW2}");
                }
            }
            catch (Exception ex)
            {
                App.Current.TryFindResource("PkiCertDetailsError", out var pkiCertDetailsError);
                model.ErrorCodes.Add($"{pkiCertDetailsError}: {ex.Message}");
                _logger.LogError($"Failed to read PKI data with error: {ex}");
            }

            return model;
        }

        private void PopulateModel(Certificate c, CertDetailsModel model)
        {
            model.Subject = c.Subject;
            model.CommonName = c.CommonName;
            model.Organization = c.Organization;
            model.ExpiryDate = c.ExpiryDate;
            model.OrganizationUnit = c.OrganizationUnit;
            model.StreetAddress = c.StreetAddress;
            model.RequestedBy = c.RequestedBy;
            model.CertificateType = c.CertificateType.ToString();
            model.GivenName = c.GivenName;
            model.SurName = c.SurName;
            model.State = c.State;
            model.ExpiryDate = c.ExpiryDate;
            model.ApiUrl = c.ExtractTaxCoreApiUrl();
            model.Tin = c.ExtractTIN();
            model.UniqueIdentifier = c.UniqueIdentifier;
            model.IssuerName = c.IssuerName;
        }

        private byte[] DecompressZLIB(byte[] data)
        {
            byte[] finalBytesToSend;
            using (MemoryStream stream = new MemoryStream())
            {
                using (BinaryWriter writer = new BinaryWriter(stream))
                {
                    Inflater inflater = new Inflater();
                    inflater.SetInput(data);

                    byte[] buffer = new byte[1024];
                    while (!inflater.IsFinished)
                    {
                        int count = inflater.Inflate(buffer);
                        writer.Write(buffer, 0, count);
                    }
                }
                finalBytesToSend = stream.ToArray();
            }

            return finalBytesToSend;
        }

        public IEnumerable<string> LoadReaders()
        {
            string[]? szReaders = null;
            try
            {
                var context = _contextFactory.Establish(SCardScope.User);

                szReaders = context.GetReaders();
                _cardReader = new SCardReader(context);
                _reader = new IsoReader(_cardReader, true);

                foreach (var sZReader in szReaders)
                {
                    _reader.Connect(sZReader, SCardShareMode.Shared, SCardProtocol.T1);
                }

                System.Threading.Thread.Sleep(500);

                return szReaders;
            }
            catch (Exception)
            {
                return szReaders ?? Array.Empty<string>();
            }
        }

        public void Disconnect()
        {
            _reader.Disconnect(SCardReaderDisposition.Leave);
        }

        public byte[]? GetInternalData() => InTransaction(ReadInternalData);

        private byte[]? ReadInternalData()
        {
            var response = SelectApplet(_reader, _apduCommandService.SelectSEApp());
            if (response.SW1 == 0x90)
            {
                response = _reader.Transmit(_apduCommandService.GetExportInternalData());
                if (response.SW1 == 0x90)
                {
                    return response.GetData();
                }
                else
                {
                    return null;
                }
            }
            else
            {
                return null;
            }
        }

        public byte[]? GetAmountStatus() => InTransaction(ReadAmountStatus);

        private byte[]? ReadAmountStatus()
        {
            var response = SelectApplet(_reader, _apduCommandService.SelectSEApp());
            if (response.SW1 == 0x90)
            {
                response = _reader.Transmit(_apduCommandService.AmountStatus());
                if (response.SW1 == 0x90)
                {
                    return response.GetData();
                }
                else if (response.SW1 == 0x63 && response.SW2 == 0x10) ;
                {
                    return null;
                }
            }
            else
            {
                return null;
            }
        }

        public List<CommandsStatusResult> ProcessingCommand(List<Command> commands) => InTransaction(() => SendCommands(commands));

        private List<CommandsStatusResult> SendCommands(List<Command> commands)
        {
            var result = new List<CommandsStatusResult>();

            try
            {
                var response = SelectApplet(_reader, _apduCommandService.SelectSEApp());

                if (response.SW1 == 0x90 && response.SW2 == 0x00)
                {
                    foreach (var item in commands)
                    {
                        if (item.Type == Enums.CommandsType.ForwardSecureElementDirective)
                        {
                            response = _reader.Transmit(_apduCommandService.SECommand(Convert.FromBase64String(item.Payload)));
                        }
                        else
                        {
                            response = _reader.Transmit(_apduCommandService.FinishAudit(Convert.FromBase64String(item.Payload)));
                        }

                        if (response.SW1 == 0x90)
                        {
                            result.Add(new CommandsStatusResult { CommandId = item.CommandId, DateAndTime = DateTime.UtcNow, Success = true });
                        }
                        else
                        {
                            result.Add(new CommandsStatusResult { CommandId = item.CommandId, DateAndTime = DateTime.UtcNow, Success = false });
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return result;
        }

        private byte[] ConvertPinToByteArray(string pin)
        {
            return pin.Select(c => byte.Parse(c.ToString())).ToArray();
        }

        private static byte[] StringToByteArray(string hex)
        {
            return Enumerable.Range(0, hex.Length)
                             .Where(x => x % 2 == 0)
                             .Select(x => Convert.ToByte(hex.Substring(x, 2), 16))
                             .ToArray();
        }

        private static string ToHax(string value)
        {
            return string.Join("",
                value.Select(c => String.Format("{0:X2}", Convert.ToInt32(c))));
        }

        private void VerifyChain(Certificate cert, CertDetailsModel model, bool isPki)
        {
            using (X509Chain chain = new X509Chain())
            {
                chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
                chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
                chain.ChainPolicy.VerificationTime = DateTime.Now;

                chain.Build(cert);

                for (int i = 0; i < chain.ChainElements.Count; i++)
                {
                    X509ChainElement element = chain.ChainElements[i];

                    if (element.ChainElementStatus.Length != 0)
                    {
                        if (isPki)
                        {
                            model.PkiVerificationInfo += Environment.NewLine;
                            model.PkiVerificationInfo += Environment.NewLine;
                            App.Current.TryFindResource("ErrorAtDepth", out var errorAtDepth);
                            model.PkiVerificationInfo += $"{errorAtDepth} {i}:{Environment.NewLine}{element.Certificate.Issuer}";
                            model.PkiVerificationInfo += Environment.NewLine;
                            model.PkiVerificationInfo += Environment.NewLine;

                            foreach (var status in element.ChainElementStatus)
                            {
                                App.Current.TryFindResource("Status", out var statusMessage);
                                model.PkiVerificationInfo += $"{statusMessage}:{Environment.NewLine}{status.Status}{Environment.NewLine}";
                                App.Current.TryFindResource("StatusInformation", out var statusInformation);
                                model.PkiVerificationInfo += $"{statusInformation}:{Environment.NewLine}{status.StatusInformation}{Environment.NewLine}";
                                model.PkiVerificationInfo += Environment.NewLine;
                            }
                        }
                        else
                        {
                            App.Current.TryFindResource("ErrorAtDepth", out var errorAtDepth);
                            model.PkiVerificationInfo += $"{errorAtDepth} {i}:{Environment.NewLine}";
                            model.PkiVerificationInfo += $"{element.Certificate.Issuer}{Environment.NewLine}{Environment.NewLine}";

                            foreach (var status in element.ChainElementStatus)
                            {
                                model.SeVerificationInfo += $"{status.Status}: {status.StatusInformation}";
                                model.SeVerificationInfo += Environment.NewLine;
                            }
                        }
                    }
                }
            }
        }
    }
}