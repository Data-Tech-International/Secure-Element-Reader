# CLAUDE.md

Secure Element Reader is a cross-platform desktop app (Avalonia 0.10, ReactiveUI, .NET 6) that reads a TaxCore smart card through a PC/SC reader. It shows the certificate data, verifies the PIN, runs the secure element audit and executes pending commands from the TaxCore API.

## Build and test

```powershell
dotnet build SecureElementReader.sln -c Release
dotnet test test/SecureElementReader.Test -c Release
```

- The projects target `net6.0`. If only a newer runtime is installed, set `DOTNET_ROLL_FORWARD=Major` to run the tests.
- Five tests already fail on `main`: the four `VerifyPin` tests in `CardReaderServiceTest` (the reader is never connected in the test) and `AboutDialogViewModelTests.TestInformation` (expects version `1.0.0`, GitVersion sets the real one). Do not treat them as a regression.
- Publishing (`.github/workflows/Publish.yml`) runs on pushes to `main` and builds self-contained single-file apps for Windows, Linux and macOS.

## Layout

- `src/SecureElementReader/Services/ApduCommandService.cs`: builds every APDU (`CommandApdu` from PCSC.Iso7816). One method per card command.
- `src/SecureElementReader/Enums/`: APDU class, instruction and P1/P2 bytes. Add new instruction codes to `ApduInstructions`.
- `src/SecureElementReader/Services/CardReaderService.cs`: connects to the reader and sends the commands. `GetCertDetails()` fills `CertDetailsModel` from the PKI applet and the SE applet.
- `src/SecureElementReader/Models/CertDetailsModel.cs`: data shown on the main view.
- `src/SecureElementReader/Views/CertDetailsView.axaml`: main view fields, bound to `CertDetailsModel`.
- `src/SecureElementReader/Properties/Translations.{EN,FR,SR,SR_BA}.axaml`: UI strings. Every new key must be added to all four files.
- `src/SecureElementReader/Proxies/TaxCoreApiProxy.cs` and `Enpoints/EndpointUrls.cs`: TaxCore API calls for audit and pending commands.

## Smart card protocol

The card has two applets:

- PKI applet: holds the client certificate and PIN. AID `A000000397425446590009` on cards with SE 3.1.1 or newer, `A000000397425446590201` on older cards. Newer cards answer `…0201` only while the PKI applet is already selected (otherwise `6A82`, or `6E00` when the SE applet is selected), so always select `…0009` first and fall back to `…0201` (`SelectPkiApplet`).
- Secure Element (SE) applet: AID `A000000748464A492D546178436F7265`. Select it before any SE command. SE commands use CLA `0x88`.

The APDU reference is the TaxCore wiki page [General Commands](https://dev.azure.com/datati/TaxCore/_wiki/wikis/Sandbox%20documentation/217050/General-Commands). Which commands exist depends on the SE applet version. Read it with Get Secure Element Version (`88 08 00 00 00`). The answer is 12 bytes: big-endian uint32 values for major, minor and patch.

## Conventions

- Every public `CardReaderService` method that sends several APDUs runs inside `InTransaction(...)`, and every SELECT goes through `SelectApplet(...)`, which logs failed answers.
- Check card responses with `SW1 == 0x90` or `StatusWord == 0x9000`. On failure, add a translated message to `model.ErrorCodes`; do not throw.
- Error strings come from translation resources through `App.Current.TryFindResource(key, out var value)`.
- Keep one failing optional read (such as the SE version) from breaking the rest of the card read.
