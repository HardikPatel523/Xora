using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;

namespace Xora.Metadata
{
    /// <summary>
    /// <see cref="IVersionControl"/> over the local Git history (no network). Read-only: only the subcommands in
    /// <see cref="AllowedCommands"/> can run (none of them run hooks), external tools (file monitor, pager, external
    /// diff, text conversion) and optional index locks are switched off, and arguments are passed to git.exe directly
    /// (no shell).
    /// Repositories owned by another Windows user (common for PackagesLocalDirectory) are read with a per-command
    /// <c>safe.directory</c> for that repository only; the user's Git configuration is never changed.
    /// </summary>
    public sealed class GitVersionControl : IVersionControl
    {
        /// <summary>The only git subcommands Xora runs (all read-only). <c>remote</c> is limited to <c>get-url</c>.</summary>
        public static readonly IReadOnlyCollection<string> AllowedCommands = new[] { "log", "cat-file", "show", "remote" };

        private static readonly Regex HashPattern = new Regex("^[0-9a-f]{7,40}$", RegexOptions.CultureInvariant);
        private readonly string gitExe;
        private readonly int timeoutSeconds;

        public GitVersionControl(string gitExecutable = null, int timeoutSeconds = 60)
        {
            gitExe = gitExecutable ?? FindGit();
            this.timeoutSeconds = Math.Max(5, timeoutSeconds);
        }

        /// <summary>True when a git executable was found.</summary>
        public bool Available => gitExe != null;

        public string GitPath => gitExe;

        /// <summary>git.exe on the PATH, otherwise the copy that ships with Visual Studio.</summary>
        public static string FindGit()
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';'))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), "git.exe");
                    if (dir.Trim().Length > 0 && File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // invalid PATH entry
                }
            }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var vsRoot = Path.Combine(programFiles, "Microsoft Visual Studio");
            if (Directory.Exists(vsRoot))
            {
                foreach (var edition in Directory.EnumerateDirectories(vsRoot).SelectMany(Directory.EnumerateDirectories).OrderByDescending(d => d))
                {
                    var candidate = Path.Combine(edition, @"Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd\git.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        /// <summary>Finds the repository by walking up from the file to a <c>.git</c> folder or file (no git call).</summary>
        public VersionedFile Locate(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return null;
            }

            var full = Path.GetFullPath(filePath);
            for (var dir = Path.GetDirectoryName(full); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                var marker = Path.Combine(dir, ".git");
                if (Directory.Exists(marker) || File.Exists(marker))
                {
                    return new VersionedFile
                    {
                        RepositoryRoot = dir,
                        FullPath = full,
                        RelativePath = full.Substring(dir.Length).TrimStart('\\', '/').Replace('\\', '/'),
                    };
                }
            }

            return null;
        }

        public async Task<IReadOnlyList<FileCommit>> GetFileHistoryAsync(VersionedFile file, int maxCommits, CancellationToken cancellationToken)
        {
            // \x1e separates commits, \x1f fields; --name-status adds the file's path (and renames) per commit.
            var output = await RunAsync(file.RepositoryRoot, new[]
            {
                "log", "--follow", "--no-ext-diff", "--no-textconv", "--no-color", "--date=iso-strict",
                "--format=%x1e%H%x1f%an%x1f%ae%x1f%aI%x1f%s", "--name-status", "-n", Math.Max(1, maxCommits).ToString(CultureInfo.InvariantCulture),
                "--", file.RelativePath,
            }, null, cancellationToken).ConfigureAwait(false);

            var commits = new List<FileCommit>();
            foreach (var record in Encoding.UTF8.GetString(output).Split('\x1e').Where(r => r.Trim().Length > 0))
            {
                var lines = record.Replace("\r", string.Empty).Split('\n');
                var fields = lines[0].Split('\x1f');
                if (fields.Length < 5 || !HashPattern.IsMatch(fields[0]))
                {
                    continue;
                }

                var commit = new FileCommit
                {
                    Hash = fields[0],
                    Author = fields[1],
                    Email = fields[2],
                    Date = DateTimeOffset.TryParse(fields[3], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : DateTimeOffset.MinValue,
                    Subject = fields[4],
                    Path = file.RelativePath,
                };
                foreach (var status in lines.Skip(1).Where(l => l.Contains("\t")))
                {
                    var parts = status.Split('\t');
                    commit.Path = parts[parts.Length - 1];
                    commit.Deleted = parts[0].StartsWith("D", StringComparison.Ordinal);
                }

                commits.Add(commit);
            }

            return commits;
        }

        public async Task<IReadOnlyDictionary<string, string>> GetFileContentsAsync(VersionedFile file, IReadOnlyList<FileCommit> commits, CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var wanted = commits.Where(c => !c.Deleted && HashPattern.IsMatch(c.Hash)).ToList();
            if (wanted.Count == 0)
            {
                return result;
            }

            // One "git cat-file --batch" process streams every version: "<hash>:<path>" in, "<oid> blob <size>\n<bytes>\n" out.
            var input = string.Join("\n", wanted.Select(c => c.Hash + ":" + c.Path)) + "\n";
            var output = await RunAsync(file.RepositoryRoot, new[] { "cat-file", "--batch" }, input, cancellationToken).ConfigureAwait(false);
            var position = 0;
            foreach (var commit in wanted)
            {
                var lineEnd = Array.IndexOf(output, (byte)'\n', position);
                if (lineEnd < 0)
                {
                    break;
                }

                var header = Encoding.UTF8.GetString(output, position, lineEnd - position).Split(' ');
                position = lineEnd + 1;
                if (header.Length == 3 && header[1] == "blob" && int.TryParse(header[2], out var size) && position + size <= output.Length)
                {
                    result[commit.Hash] = Decode(output, position, size);
                    position += size + 1; // content and its trailing newline
                }
                else
                {
                    result[commit.Hash] = null; // "<object> missing"
                }
            }

            return result;
        }

        public async Task<CommitDetail> GetCommitAsync(VersionedFile file, string hash, CancellationToken cancellationToken)
        {
            if (!HashPattern.IsMatch(hash ?? string.Empty))
            {
                throw new ArgumentException("Not a commit hash: " + hash);
            }

            var header = Encoding.UTF8.GetString(await RunAsync(file.RepositoryRoot, new[]
            {
                "show", "--no-patch", "--no-color", "--format=%H%x1f%an%x1f%ae%x1f%aI%x1f%P%x1f%B", hash,
            }, null, cancellationToken).ConfigureAwait(false)).Split('\x1f');
            var files = Encoding.UTF8.GetString(await RunAsync(file.RepositoryRoot, new[]
            {
                "show", "--no-ext-diff", "--no-textconv", "--no-color", "--name-status", "--format=", hash,
            }, null, cancellationToken).ConfigureAwait(false));

            return new CommitDetail
            {
                Hash = header.ElementAtOrDefault(0)?.Trim(),
                Author = header.ElementAtOrDefault(1),
                Email = header.ElementAtOrDefault(2),
                Date = DateTimeOffset.TryParse(header.ElementAtOrDefault(3), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : DateTimeOffset.MinValue,
                Parents = (header.ElementAtOrDefault(4) ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries),
                Message = (header.ElementAtOrDefault(5) ?? string.Empty).Trim(),
                Files = files.Replace("\r", string.Empty).Split('\n').Where(l => l.Contains("\t")).Select(l =>
                {
                    var parts = l.Split('\t');
                    return new CommitFile { Status = parts[0].Substring(0, 1), Path = parts[parts.Length - 1] };
                }).ToList(),
            };
        }

        public async Task<string> GetCommitUrlAsync(VersionedFile file, string hash, CancellationToken cancellationToken)
        {
            if (!HashPattern.IsMatch(hash ?? string.Empty))
            {
                return null;
            }

            var remote = Encoding.UTF8.GetString(await RunAsync(file.RepositoryRoot, new[] { "remote", "get-url", "origin" }, null, cancellationToken).ConfigureAwait(false)).Trim();
            return CommitUrl(remote, hash);
        }

        /// <summary>Commit page for Azure DevOps and GitHub https remotes (credentials stripped); null otherwise.</summary>
        public static string CommitUrl(string remote, string hash)
        {
            if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !HashPattern.IsMatch(hash ?? string.Empty))
            {
                return null;
            }

            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(0, path.Length - 4);
            }

            var host = uri.Host.ToLowerInvariant();
            var isAzure = host.EndsWith(".visualstudio.com", StringComparison.Ordinal) || host == "dev.azure.com";
            if (!isAzure && host != "github.com")
            {
                return null;
            }

            return "https://" + uri.Host + path + "/commit/" + hash;
        }

        /// <summary>Builds the full argument list for a subcommand. Public for the read-only guard test.</summary>
        public static IReadOnlyList<string> BuildArguments(string repositoryRoot, IReadOnlyList<string> command)
        {
            if (command == null || command.Count == 0 || !AllowedCommands.Contains(command[0]))
            {
                throw new InvalidOperationException("Git command not allowed: " + (command == null || command.Count == 0 ? "(none)" : command[0]));
            }

            if (command[0] == "remote" && (command.Count != 3 || command[1] != "get-url"))
            {
                throw new InvalidOperationException("Only 'git remote get-url' is allowed.");
            }

            var root = repositoryRoot.Replace('\\', '/');
            return new[]
            {
                "--no-pager",
                "-c", "safe.directory=" + root,
                "-c", "core.fsmonitor=false",
                "-c", "core.quotepath=off",
                "-c", "log.showSignature=false",
                "-c", "i18n.logOutputEncoding=utf-8",
                "-C", repositoryRoot,
            }.Concat(command).ToList();
        }

        /// <summary>Quotes one argument for CreateProcess (MSVCRT rules), so no value can split into extra arguments.</summary>
        public static string Quote(string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"', '\n' }) < 0)
            {
                return argument;
            }

            var quoted = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var ch in argument)
            {
                if (ch == '\\')
                {
                    backslashes++;
                    continue;
                }

                quoted.Append('\\', ch == '"' ? backslashes * 2 + 1 : backslashes);
                backslashes = 0;
                quoted.Append(ch);
            }

            quoted.Append('\\', backslashes * 2).Append('"');
            return quoted.ToString();
        }

        private async Task<byte[]> RunAsync(string repositoryRoot, IReadOnlyList<string> command, string input, CancellationToken cancellationToken)
        {
            if (gitExe == null)
            {
                throw new InvalidOperationException("Git was not found (neither on the PATH nor in Visual Studio).");
            }

            var start = new ProcessStartInfo(gitExe, string.Join(" ", BuildArguments(repositoryRoot, command).Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input != null,
                WorkingDirectory = repositoryRoot,
            };
            start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            start.EnvironmentVariables["GIT_OPTIONAL_LOCKS"] = "0"; // never write the index while reading

            using (var process = Process.Start(start))
            using (cancellationToken.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } }))
            {
                var stdout = new MemoryStream();
                var copyOut = process.StandardOutput.BaseStream.CopyToAsync(stdout);
                var readErr = process.StandardError.ReadToEndAsync();
                if (input != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(input);
                    await process.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
                    process.StandardInput.Close();
                }

                var streams = Task.WhenAll(copyOut, readErr);
                var finished = await Task.WhenAny(streams, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (finished != streams || !process.WaitForExit(10000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw new TimeoutException("git " + command[0] + " did not finish within " + timeoutSeconds + " s.");
                }

                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException("git " + command[0] + " failed: " + (await readErr.ConfigureAwait(false)).Trim());
                }

                return stdout.ToArray();
            }
        }

        private static string Decode(byte[] bytes, int index, int count)
        {
            // Element XML is UTF-8 (often with a BOM).
            if (count >= 3 && bytes[index] == 0xEF && bytes[index + 1] == 0xBB && bytes[index + 2] == 0xBF)
            {
                index += 3;
                count -= 3;
            }

            return Encoding.UTF8.GetString(bytes, index, count);
        }
    }
}
