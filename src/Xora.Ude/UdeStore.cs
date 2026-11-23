using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace Xora.Ude
{
    /// <summary>
    /// Local persistence under <c>%LOCALAPPDATA%\Xora\ude</c>: environments, settings, per-project preferences and the
    /// deployment history. Plain JSON without secrets (tokens live in the PAC CLI's protected cache; the Azure DevOps
    /// token in <see cref="SecretStore"/>). Every write goes through a temporary file and a named mutex so two Visual
    /// Studio instances cannot interleave a file.
    /// </summary>
    public sealed class UdeStore
    {
        public const int MaxHistory = 500;

        private readonly object gate = new object();
        private readonly string mutexName;

        public UdeStore(string folder)
        {
            Folder = folder ?? throw new ArgumentNullException(nameof(folder));
            Directory.CreateDirectory(folder);
            LogFolder = Path.Combine(folder, "logs");
            mutexName = @"Local\Xora.Ude." + Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(folder))).ToString("x");
        }

        public static string DefaultFolder => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Xora", "ude");

        public string Folder { get; }

        public string LogFolder { get; }

        private string EnvironmentsFile => Path.Combine(Folder, "environments.json");

        private string SettingsFile => Path.Combine(Folder, "settings.json");

        private string PreferencesFile => Path.Combine(Folder, "preferences.json");

        private string HistoryFile => Path.Combine(Folder, "history.json");

        public List<UdeEnvironment> LoadEnvironments() => Read<List<UdeEnvironment>>(EnvironmentsFile) ?? new List<UdeEnvironment>();

        public UdeSettings LoadSettings() => Read<UdeSettings>(SettingsFile) ?? new UdeSettings();

        public void SaveSettings(UdeSettings settings) => Write(SettingsFile, settings);

        public List<DeploymentRecord> LoadHistory() => Read<List<DeploymentRecord>>(HistoryFile) ?? new List<DeploymentRecord>();

        /// <summary>Inserts or replaces an environment by id (load, change, save under the mutex).</summary>
        public void Upsert(UdeEnvironment environment)
        {
            Update(EnvironmentsFile, (List<UdeEnvironment> list) =>
            {
                var index = list.FindIndex(e => e.Id == environment.Id);
                if (index >= 0)
                {
                    list[index] = environment;
                }
                else
                {
                    list.Add(environment);
                }
            });
        }

        /// <summary>Applies <paramref name="change"/> to the stored environment with that id (no-op when it was removed meanwhile).</summary>
        public UdeEnvironment UpdateEnvironment(string id, Action<UdeEnvironment> change)
        {
            UdeEnvironment result = null;
            Update(EnvironmentsFile, (List<UdeEnvironment> list) =>
            {
                result = list.FirstOrDefault(e => e.Id == id);
                if (result != null)
                {
                    change(result);
                }
            });
            return result;
        }

        public bool RemoveEnvironment(string id)
        {
            var removed = false;
            Update(EnvironmentsFile, (List<UdeEnvironment> list) => removed = list.RemoveAll(e => e.Id == id) > 0);
            Update(PreferencesFile, (List<DeploymentPreference> list) =>
            {
                foreach (var preference in list)
                {
                    preference.TargetIds.RemoveAll(t => t == id);
                }
            });
            return removed;
        }

        public DeploymentPreference LoadPreference(string scope)
        {
            if (string.IsNullOrEmpty(scope))
            {
                return null;
            }

            return (Read<List<DeploymentPreference>>(PreferencesFile) ?? new List<DeploymentPreference>())
                .FirstOrDefault(p => string.Equals(p.Scope, scope, StringComparison.OrdinalIgnoreCase));
        }

        public void SavePreference(DeploymentPreference preference)
        {
            if (string.IsNullOrEmpty(preference?.Scope))
            {
                return;
            }

            preference.UpdatedUtc = DateTime.UtcNow;
            Update(PreferencesFile, (List<DeploymentPreference> list) =>
            {
                list.RemoveAll(p => string.Equals(p.Scope, preference.Scope, StringComparison.OrdinalIgnoreCase));
                list.Add(preference);

                // Bounded: forget the oldest scopes.
                if (list.Count > 200)
                {
                    list.Sort((a, b) => b.UpdatedUtc.CompareTo(a.UpdatedUtc));
                    list.RemoveRange(200, list.Count - 200);
                }
            });
        }

        /// <summary>Inserts or replaces a history record (newest first, bounded).</summary>
        public void SaveRecord(DeploymentRecord record)
        {
            Update(HistoryFile, (List<DeploymentRecord> list) =>
            {
                list.RemoveAll(r => r.Id == record.Id);
                list.Insert(0, record);
                list.Sort((a, b) => b.StartedUtc.CompareTo(a.StartedUtc));
                if (list.Count > MaxHistory)
                {
                    list.RemoveRange(MaxHistory, list.Count - MaxHistory);
                }
            });
        }

        /// <summary>
        /// Records left Running by a Visual Studio that closed or crashed are not known to have finished: they become
        /// <see cref="DeploymentState.Unknown"/>, never success.
        /// </summary>
        public int MarkInterrupted(IEnumerable<string> activeIds)
        {
            var active = new HashSet<string>(activeIds ?? Enumerable.Empty<string>());
            var count = 0;
            Update(HistoryFile, (List<DeploymentRecord> list) =>
            {
                foreach (var record in list.Where(r => (r.State == DeploymentState.Running || r.State == DeploymentState.Pending) && !active.Contains(r.Id) && !IsAlive(r.OwnerProcessId)))
                {
                    record.State = DeploymentState.Unknown;
                    record.Error = record.Error ?? "Visual Studio closed while this deployment was running. Check the environment before retrying.";
                    foreach (var target in record.Targets.Where(t => t.State == DeploymentState.Running || t.State == DeploymentState.Pending))
                    {
                        target.State = target.State == DeploymentState.Running ? DeploymentState.Unknown : DeploymentState.Skipped;
                    }

                    count++;
                }
            });
            return count;
        }

        private static bool IsAlive(int processId)
        {
            if (processId <= 0 || processId == System.Diagnostics.Process.GetCurrentProcess().Id)
            {
                return false;
            }

            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(processId))
                {
                    return !process.HasExited;
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public string NewLogFile(string deploymentId, string name)
        {
            var folder = Path.Combine(LogFolder, deploymentId);
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, UdeValidation.SafeFileName(name) + ".log");
        }

        private T Read<T>(string file)
            where T : class
        {
            lock (gate)
            {
                using (var mutex = Acquire())
                {
                    return ReadUnlocked<T>(file);
                }
            }
        }

        private void Write<T>(string file, T value)
        {
            lock (gate)
            {
                using (var mutex = Acquire())
                {
                    WriteUnlocked(file, value);
                }
            }
        }

        private void Update<T>(string file, Action<List<T>> change)
        {
            lock (gate)
            {
                using (var mutex = Acquire())
                {
                    var list = ReadUnlocked<List<T>>(file) ?? new List<T>();
                    change(list);
                    WriteUnlocked(file, list);
                }
            }
        }

        private static T ReadUnlocked<T>(string file)
            where T : class
        {
            if (!File.Exists(file))
            {
                return null;
            }

            try
            {
                return UdeJson.Deserialize<T>(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is IOException)
            {
                // A corrupt file is kept aside, never silently overwritten.
                try
                {
                    File.Copy(file, file + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), true);
                }
                catch (IOException)
                {
                }

                return null;
            }
        }

        private static void WriteUnlocked<T>(string file, T value)
        {
            var temp = file + ".tmp";
            File.WriteAllText(temp, UdeJson.Serialize(value));
            if (File.Exists(file))
            {
                File.Replace(temp, file, null);
            }
            else
            {
                File.Move(temp, file);
            }
        }

        private MutexLease Acquire() => new MutexLease(mutexName);

        private sealed class MutexLease : IDisposable
        {
            private readonly Mutex mutex;
            private readonly bool owned;

            public MutexLease(string name)
            {
                mutex = new Mutex(false, name);
                try
                {
                    owned = mutex.WaitOne(TimeSpan.FromSeconds(10));
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }
            }

            public void Dispose()
            {
                if (owned)
                {
                    mutex.ReleaseMutex();
                }

                mutex.Dispose();
            }
        }
    }

    /// <summary>JSON for the store (JavaScriptSerializer, as the rest of Xora; enums are written as numbers).</summary>
    public static class UdeJson
    {
        public static string Serialize(object value) => new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 }.Serialize(value);

        public static T Deserialize<T>(string json) => new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 }.Deserialize<T>(json);
    }
}
