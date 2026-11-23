using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Xora.Ude.Pac
{
    public sealed class PacInstallResult
    {
        public bool Succeeded { get; set; }

        /// <summary>Path of the installed pac.exe when <see cref="Succeeded"/>.</summary>
        public string PacPath { get; set; }

        public string Version { get; set; }

        /// <summary>What went wrong, in words the user can act on.</summary>
        public string Problem { get; set; }
    }

    /// <summary>
    /// Installs the Windows (.NET Framework) build of Power Platform CLI for the current user, without Windows Installer
    /// or administrator rights: Microsoft's <c>Microsoft.PowerApps.CLI</c> package from nuget.org, unpacked into
    /// <c>%LOCALAPPDATA%\Microsoft\PowerAppsCLI\Microsoft.PowerApps.CLI.&lt;version&gt;</c>, the folder the MSI itself uses and
    /// <see cref="PacCli.Locate(string)"/> searches first. The Windows build is required: only it runs Package Deployer
    /// (unified packages). pac.exe is used only when its Authenticode signature is valid and from Microsoft Corporation.
    /// Started only by the user, who accepts the package license (it requires acceptance) in UDE Manager first.
    /// </summary>
    public sealed class PacInstaller
    {
        public const string PackageId = "Microsoft.PowerApps.CLI";
        public const string LicenseUrl = "https://www.nuget.org/packages/Microsoft.PowerApps.CLI";
        private const string Feed = "https://api.nuget.org/v3-flatcontainer/microsoft.powerapps.cli/";
        private const long MaxPackageBytes = 1L << 30;

        private readonly HttpMessageHandler handler;
        private readonly string installRoot;
        private readonly Func<string, string> verifySignature;

        public PacInstaller(HttpMessageHandler handler = null, string installRoot = null, Func<string, string> verifySignature = null)
        {
            this.handler = handler;
            this.installRoot = installRoot ?? DefaultInstallRoot;
            this.verifySignature = verifySignature ?? VerifyMicrosoftSignature;
        }

        public static string DefaultInstallRoot =>
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Microsoft", "PowerAppsCLI");

        /// <summary>Downloads and installs the newest stable version. <paramref name="onLine"/> receives progress text.</summary>
        public async Task<PacInstallResult> InstallAsync(Action<string> onLine, CancellationToken cancellationToken)
        {
            using (var http = handler == null ? new HttpClient() : new HttpClient(handler, false))
            {
                http.Timeout = TimeSpan.FromMinutes(30);
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Xora-UDE-Manager");
                string version;
                try
                {
                    onLine?.Invoke("Looking up the latest " + PackageId + " on nuget.org…");
                    var index = await http.GetStringAsync(Feed + "index.json").ConfigureAwait(false);
                    version = LatestStable(index);
                }
                catch (HttpRequestException ex)
                {
                    return Fail("nuget.org could not be reached (" + (ex.InnerException?.Message ?? ex.Message) + "). Check the network or proxy, or install from https://aka.ms/PowerAppsCLI.");
                }

                if (version == null)
                {
                    return Fail("nuget.org returned no stable version of " + PackageId + ".");
                }

                var target = Path.Combine(installRoot, PackageId + "." + version);
                var pac = Path.Combine(target, "tools", "pac.exe");
                if (File.Exists(pac) && verifySignature(pac) == null)
                {
                    onLine?.Invoke("Version " + version + " is already installed.");
                    return new PacInstallResult { Succeeded = true, PacPath = pac, Version = version };
                }

                Directory.CreateDirectory(installRoot);
                var download = Path.Combine(installRoot, ".xora-" + version + ".nupkg");
                var staging = target + ".xora-staging";
                try
                {
                    onLine?.Invoke("Downloading " + PackageId + " " + version + "…");
                    var url = Feed + version.ToLowerInvariant() + "/microsoft.powerapps.cli." + version.ToLowerInvariant() + ".nupkg";
                    using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            return Fail("Download failed: HTTP " + (int)response.StatusCode + " from nuget.org.");
                        }

                        var total = response.Content.Headers.ContentLength ?? 0;
                        using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var file = new FileStream(download, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var buffer = new byte[81920];
                            long read = 0;
                            var reported = -1;
                            int n;
                            while ((n = await source.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                            {
                                read += n;
                                if (read > MaxPackageBytes)
                                {
                                    return Fail("The download is larger than expected; stopped.");
                                }

                                await file.WriteAsync(buffer, 0, n, cancellationToken).ConfigureAwait(false);
                                var percent = total > 0 ? (int)(read * 100 / total) : -1;
                                if (percent >= 0 && percent / 10 != reported)
                                {
                                    reported = percent / 10;
                                    onLine?.Invoke("Downloading " + version + "… " + percent + "% of " + (total >> 20) + " MB");
                                }
                            }
                        }
                    }

                    onLine?.Invoke("Unpacking…");
                    if (Directory.Exists(staging))
                    {
                        Directory.Delete(staging, true);
                    }

                    await Task.Run(() => Extract(download, staging), cancellationToken).ConfigureAwait(false);
                    var stagedPac = Path.Combine(staging, "tools", "pac.exe");
                    if (!File.Exists(stagedPac) || !File.Exists(stagedPac + ".config"))
                    {
                        return Fail("The downloaded package does not contain the Windows build of pac.exe (tools\\pac.exe).");
                    }

                    onLine?.Invoke("Verifying the Microsoft signature of pac.exe…");
                    var signature = verifySignature(stagedPac);
                    if (signature != null)
                    {
                        return Fail("pac.exe failed the signature check, so it was not installed: " + signature);
                    }

                    if (Directory.Exists(target))
                    {
                        Directory.Delete(target, true);
                    }

                    Directory.Move(staging, target);
                    onLine?.Invoke("Installed " + version + " in " + target);
                    return new PacInstallResult { Succeeded = true, PacPath = pac, Version = version };
                }
                catch (HttpRequestException ex)
                {
                    return Fail("The download failed: " + (ex.InnerException?.Message ?? ex.Message));
                }
                catch (InvalidDataException ex)
                {
                    return Fail("The downloaded package is not a valid archive: " + ex.Message);
                }
                catch (IOException ex)
                {
                    return Fail("The package could not be written to " + installRoot + ": " + ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    return Fail("No permission to write to " + installRoot + ": " + ex.Message);
                }
                finally
                {
                    TryDelete(download);
                    if (Directory.Exists(staging))
                    {
                        try
                        {
                            Directory.Delete(staging, true);
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                }
            }
        }

        private static PacInstallResult Fail(string problem) => new PacInstallResult { Problem = problem };

        /// <summary>The highest version without a pre-release label from a flat-container <c>index.json</c>. Public for tests.</summary>
        public static string LatestStable(string indexJson)
        {
            var data = new JavaScriptSerializer().DeserializeObject(indexJson) as System.Collections.Generic.Dictionary<string, object>;
            if (data == null || !(data.TryGetValue("versions", out var list) && list is object[] versions))
            {
                return null;
            }

            return versions.OfType<string>()
                .Where(v => v.IndexOf('-') < 0 && Version.TryParse(v, out _))
                .OrderByDescending(v => Version.Parse(v))
                .FirstOrDefault();
        }

        /// <summary>Extracts every entry under <paramref name="destination"/>, refusing paths that would leave it. Public for tests.</summary>
        public static void Extract(string archive, string destination)
        {
            var root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";
            using (var zip = ZipFile.OpenRead(archive))
            {
                foreach (var entry in zip.Entries)
                {
                    var path = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', '\\')));
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("The archive contains an entry outside its folder: " + entry.FullName);
                    }

                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(path);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    entry.ExtractToFile(path, true);
                }
            }
        }

        private static void TryDelete(string file)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>
        /// Null when <paramref name="file"/> has a valid Authenticode signature (WinVerifyTrust, the Windows API Explorer
        /// uses) whose signer is Microsoft Corporation; otherwise the reason.
        /// </summary>
        public static string VerifyMicrosoftSignature(string file)
        {
            var result = WinTrust.Verify(file);
            if (result != 0)
            {
                return "Windows reports the signature as not valid (0x" + result.ToString("X8") + ").";
            }

            try
            {
                var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
                var organization = certificate.GetNameInfo(X509NameType.SimpleName, false);
                return certificate.Subject.IndexOf("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase) >= 0
                    ? null
                    : "it is signed by " + organization + ", not Microsoft Corporation.";
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                return "the signer could not be read: " + ex.Message;
            }
        }

        private static class WinTrust
        {
            private static readonly Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

            public static uint Verify(string file)
            {
                var fileInfo = new FileInfo { cbStruct = (uint)Marshal.SizeOf(typeof(FileInfo)), pcwszFilePath = file };
                var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FileInfo)));
                Marshal.StructureToPtr(fileInfo, filePtr, false);
                var data = new Data
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(Data)),
                    dwUIChoice = 2, // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE: no network round-trip for CRLs
                    dwUnionChoice = 1, // WTD_CHOICE_FILE
                    pFile = filePtr,
                    dwStateAction = 0,
                    dwProvFlags = 0x00000080, // WTD_CACHE_ONLY_URL_RETRIEVAL
                };
                var action = GenericVerifyV2;
                try
                {
                    return WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                }
                finally
                {
                    Marshal.DestroyStructure(filePtr, typeof(FileInfo));
                    Marshal.FreeHGlobal(filePtr);
                }
            }

            [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
            private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid action, ref Data data);

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct FileInfo
            {
                public uint cbStruct;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string pcwszFilePath;
                public IntPtr hFile;
                public IntPtr pgKnownSubject;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct Data
            {
                public uint cbStruct;
                public IntPtr pPolicyCallbackData;
                public IntPtr pSIPClientData;
                public uint dwUIChoice;
                public uint fdwRevocationChecks;
                public uint dwUnionChoice;
                public IntPtr pFile;
                public uint dwStateAction;
                public IntPtr hWVTStateData;
                public IntPtr pwszURLReference;
                public uint dwProvFlags;
                public uint dwUIContext;
                public IntPtr pSignatureSettings;
            }
        }
    }
}
