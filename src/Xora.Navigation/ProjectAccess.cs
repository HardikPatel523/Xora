using System;
using System.Collections.Generic;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Xora.Metadata;

namespace Xora.Navigation
{
    /// <summary>The D365 project the developer is working in, and how it was found.</summary>
    public sealed class ActiveProjectInfo
    {
        public string File { get; set; }

        /// <summary><c>selected in Solution Explorer</c>, <c>active document</c> or <c>startup project</c>.</summary>
        public string Source { get; set; }

        public D365ProjectFile Project { get; set; }

        /// <summary>Why no D365 project was found (null when found).</summary>
        public string Problem { get; set; }
    }

    /// <summary>
    /// Finds the active Dynamics 365 project through DTE: the project selected in Solution Explorer, else the project of
    /// the active document, else the first startup project. Only <c>.rnrproj</c> projects count; the project file is read
    /// from disk (read-only).
    /// </summary>
    public static class ProjectAccess
    {
        public static ActiveProjectInfo GetActiveD365Project()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new ActiveProjectInfo();
            if (!(Package.GetGlobalService(typeof(DTE)) is DTE dte) || dte.Solution == null || !dte.Solution.IsOpen)
            {
                result.Problem = "No solution is open.";
                return result;
            }

            foreach (var (file, source) in Candidates(dte))
            {
                if (!D365ProjectFile.IsD365Project(file))
                {
                    continue;
                }

                try
                {
                    result.File = file;
                    result.Source = source;
                    result.Project = D365ProjectFile.Load(file);
                    return result;
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException)
                {
                    result.Problem = "The project file " + file + " could not be read: " + ex.Message;
                    return result;
                }
            }

            result.Problem = "The open solution has no active Dynamics 365 project (.rnrproj).";
            return result;
        }

        private static IEnumerable<(string file, string source)> Candidates(DTE dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var list = new List<(string, string)>();
            try
            {
                if (dte.ActiveSolutionProjects is Array selected)
                {
                    foreach (var item in selected)
                    {
                        if (item is Project project)
                        {
                            list.Add((SafeFullName(project), "selected in Solution Explorer"));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException || ex is NotImplementedException)
            {
            }

            try
            {
                var project = dte.ActiveDocument?.ProjectItem?.ContainingProject;
                if (project != null)
                {
                    list.Add((SafeFullName(project), "active document"));
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException || ex is ArgumentException)
            {
            }

            try
            {
                if (dte.Solution.SolutionBuild?.StartupProjects is Array startup)
                {
                    foreach (var name in startup)
                    {
                        if (name is string uniqueName)
                        {
                            var project = FindProject(dte.Solution.Projects, uniqueName);
                            if (project != null)
                            {
                                list.Add((SafeFullName(project), "startup project"));
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException)
            {
            }

            return list;
        }

        private static Project FindProject(Projects projects, string uniqueName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (Project project in projects)
            {
                var found = FindProject(project, uniqueName);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private static Project FindProject(Project project, string uniqueName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (string.Equals(project.UniqueName, uniqueName, StringComparison.OrdinalIgnoreCase))
                {
                    return project;
                }

                // Solution folders hold projects as sub-items.
                var items = project.ProjectItems;
                if (items == null)
                {
                    return null;
                }

                foreach (ProjectItem item in items)
                {
                    if (item.SubProject != null)
                    {
                        var found = FindProject(item.SubProject, uniqueName);
                        if (found != null)
                        {
                            return found;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is NotImplementedException)
            {
            }

            return null;
        }

        private static string SafeFullName(Project project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                return project.FullName;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is NotImplementedException)
            {
                return null;
            }
        }
    }
}
