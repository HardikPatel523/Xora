using System;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Xora.Navigation
{
    /// <summary>
    /// The only place where Xora touches the Dynamics 365 Visual Studio tools. Everything is late-bound, so Xora
    /// neither compiles against nor redistributes Microsoft D365 assemblies.
    /// <para>
    /// COMPATIBILITY RISK: <c>Microsoft.Dynamics.Framework.Tools.ProjectSystem.Navigation.NavigationUtil</c> is a public
    /// type in an undocumented API surface (verified on tools 7.0.8199.32: public ctor (IServiceProvider) and
    /// <c>OpenXppSourceFileFromXml(string, int, int, bool)</c>). If it changes, navigation falls back to opening the
    /// element file with Visual Studio's registered editor.
    /// </para>
    /// </summary>
    public static class D365ToolsAdapter
    {
        /// <summary>Package registered by the D365 tools for the Finance and Operations editor factory.</summary>
        public static readonly Guid DynamicsToolsPackage = new Guid("f4a21ad2-9481-4d82-94ea-70e9c96ab4ff");

        private const string ProjectSystemAssemblyPrefix = "Microsoft.Dynamics.Framework.Tools.ProjectSystem.";
        private const string NavigationUtilType = "Microsoft.Dynamics.Framework.Tools.ProjectSystem.Navigation.NavigationUtil";

        /// <summary>Version of the loaded D365 tools project-system assembly, or null.</summary>
        public static string ToolsVersion
        {
            get
            {
                var assembly = FindProjectSystemAssembly();
                return assembly == null ? null : assembly.GetName().Name + " " + (assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? assembly.GetName().Version.ToString());
            }
        }

        /// <summary>Opens an element's X++ source in the D365 code editor. Must run on the UI thread.</summary>
        public static bool TryOpenXppSource(IServiceProvider serviceProvider, string elementXmlFile, int line, int column, out string error)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            error = null;
            try
            {
                EnsureToolsLoaded();
                var assembly = FindProjectSystemAssembly();
                if (assembly == null)
                {
                    error = "The Dynamics 365 Finance and Operations tools are not loaded.";
                    return false;
                }

                var type = assembly.GetType(NavigationUtilType, throwOnError: false);
                var method = type?.GetMethod("OpenXppSourceFileFromXml", BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(string), typeof(int), typeof(int), typeof(bool) }, null);
                var constructor = type?.GetConstructor(new[] { typeof(IServiceProvider) });
                if (method == null || constructor == null)
                {
                    error = "This version of the D365 tools does not expose NavigationUtil.OpenXppSourceFileFromXml.";
                    return false;
                }

                var navigationUtil = constructor.Invoke(new object[] { serviceProvider });
                method.Invoke(navigationUtil, new object[] { elementXmlFile, Math.Max(1, line), Math.Max(1, column), true });
                return true;
            }
            catch (TargetInvocationException ex)
            {
                error = ex.InnerException?.Message ?? ex.Message;
                return false;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Opens an element (table, form, entity, …) in its D365 designer. Must run on the UI thread.</summary>
        public static bool TryOpenDesigner(IServiceProvider serviceProvider, string elementXmlFile, out string error)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            error = null;
            try
            {
                EnsureToolsLoaded();
                var type = FindProjectSystemAssembly()?.GetType(NavigationUtilType, throwOnError: false);
                var method = type?.GetMethod("OpenDesigner", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
                var constructor = type?.GetConstructor(new[] { typeof(IServiceProvider) });
                if (method == null || constructor == null)
                {
                    error = "This version of the D365 tools does not expose NavigationUtil.OpenDesigner.";
                    return false;
                }

                method.Invoke(constructor.Invoke(new object[] { serviceProvider }), new object[] { elementXmlFile });
                return true;
            }
            catch (TargetInvocationException ex)
            {
                error = ex.InnerException?.Message ?? ex.Message;
                return false;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                error = ex.Message;
                return false;
            }
        }

        private static void EnsureToolsLoaded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (FindProjectSystemAssembly() != null)
            {
                return;
            }

            if (Package.GetGlobalService(typeof(SVsShell)) is IVsShell shell)
            {
                var guid = DynamicsToolsPackage;
                shell.LoadPackage(ref guid, out _);
            }
        }

        private static Assembly FindProjectSystemAssembly() =>
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && a.GetName().Name.StartsWith(ProjectSystemAssemblyPrefix, StringComparison.Ordinal))
                .OrderByDescending(a => a.GetName().Name, StringComparer.Ordinal)
                .FirstOrDefault();
    }
}
