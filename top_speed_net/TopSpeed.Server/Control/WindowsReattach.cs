using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using TopSpeed.Localization;
using TopSpeed.Runtime;
using TopSpeed.Server.Updates;

namespace TopSpeed.Server.Control
{
    /// <summary>
    /// What an attached window does on Windows when its server leaves to update: hands the
    /// window to a small PowerShell script that waits for the update to finish and the server to
    /// come back, and then runs the updated program, attached again, in the same window.
    ///
    /// This process cannot wait as itself. Windows locks the files a running program was loaded
    /// from, and the updater replaces exactly those, so the window has to have left before the
    /// first one is written. PowerShell lives in the Windows folder and holds nothing in this
    /// one. Nor can it become the script the way the Linux and macOS window does, because
    /// Windows has no exec: the script is started alongside it in the same console and this
    /// process then leaves.
    ///
    /// That only works when nothing else will start reading the keyboard once this process has
    /// gone, as when it was started from a file manager. Started from a command prompt, the
    /// prompt is waiting on this process and comes back the moment it leaves, and the script and
    /// the prompt would then both be reading what is typed. There the window says the server is
    /// updating and leaves, as it always did.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class WindowsReattach
    {
        /// <summary>
        /// How long the script waits for the update to finish before going on anyway: the point
        /// past which everything else treats the marker as abandoned.
        /// </summary>
        private static int UpdateWaitSeconds => (int)UpdateMarker.AssumeAbandonedAfter.TotalSeconds;

        /// <summary>How long to wait for the server to open its endpoint once the update is done.</summary>
        private const int ServerWaitSeconds = 60;

        /// <summary>
        /// Starts the script and says so. Returns false, having started nothing, when this
        /// process shares its console or the script could not be started; the caller then says
        /// to run the program again, as before.
        /// </summary>
        public static bool TryWaitAndAttachAgain(string directory)
        {
            if (!HasConsoleToItself())
                return false;

            var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powerShell))
                return false;

            var program = Environment.ProcessPath
                ?? Path.Combine(directory, RuntimeAssetResolver.ResolveExecutableFileName(ServerUpdateConfig.Default.ServerEntryName));

            var script = BuildScript(
                directory,
                program,
                ControlEndpoint.PipeNameFor(directory),
                LocalizationService.Translate(LocalizationService.Mark("Press Enter to close this window.")));

            var startInfo = new ProcessStartInfo(powerShell)
            {
                UseShellExecute = false,

                // Out of the server folder, so the script holds nothing there while it waits.
                WorkingDirectory = Environment.SystemDirectory
            };
            startInfo.ArgumentList.Add("-NoLogo");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");

            // Encoded so that no folder name, however it is spelled, has to survive being quoted
            // on a command line.
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

            try
            {
                using var started = Process.Start(startInfo);
                if (started == null)
                    return false;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is IOException || e is InvalidOperationException)
            {
                return false;
            }

            Say(LocalizationService.Mark("The server is updating. This window will attach to it again when it is back."));
            return true;
        }

        /// <summary>
        /// The script the window is handed to. Built apart from being run so it can be read
        /// without a console to run it in.
        /// </summary>
        public static string BuildScript(string directory, string program, string pipeName, string closePrompt)
        {
            var script = new StringBuilder();

            // Windows PowerShell draws a progress bar the first time it loads its modules, over
            // the top of the window and into whatever a screen reader is following.
            script.Append("$ProgressPreference = 'SilentlyContinue'\n");
            script.Append("$dir = ").Append(Quote(directory)).Append('\n');
            script.Append("$marker = Join-Path $dir ").Append(Quote(UpdateMarker.FileName)).Append('\n');
            script.Append("$pipe = ").Append(Quote(@"\\.\pipe\" + pipeName)).Append('\n');

            // The update first: the marker is cleared once the files are in place. Bounded, as
            // every wait on this file is.
            script.Append("$i = 0\n");
            script.Append("while ((Test-Path -LiteralPath $marker) -and $i -lt ")
                .Append((UpdateWaitSeconds * 2).ToString(CultureInfo.InvariantCulture))
                .Append(") { Start-Sleep -Milliseconds 500; $i++ }\n");

            // Then the server, which takes a moment to start and to open its endpoint. Nothing
            // from the old server can be mistaken for it: a pipe goes with the process that made
            // it, and that process was gone before the updater began.
            script.Append("$j = 0\n");
            script.Append("while ($j -lt ")
                .Append((ServerWaitSeconds * 2).ToString(CultureInfo.InvariantCulture))
                .Append(") { try { if ([System.IO.Directory]::GetFiles('\\\\.\\pipe\\') -contains $pipe) { break } } catch { }; Start-Sleep -Milliseconds 500; $j++ }\n");

            // Run from the folder, as the window it replaces was.
            script.Append("Set-Location -LiteralPath $dir\n");
            script.Append("& ").Append(Quote(program)).Append(" --attach\n");

            // A window that could not attach says why and then closes with the script. Started
            // from a file manager, that is before anybody could hear it, so it waits to be told.
            script.Append("if ($LASTEXITCODE -ne 0) { [Console]::WriteLine(").Append(Quote(closePrompt))
                .Append("); [void][Console]::ReadLine() }\n");
            return script.ToString();
        }

        /// <summary>A PowerShell string that means exactly the text given and expands nothing.</summary>
        private static string Quote(string text)
        {
            return "'" + text.Replace("'", "''") + "'";
        }

        /// <summary>
        /// Whether the program that started this one is sharing its console, which is what a
        /// prompt does: it waits on this process and takes the keyboard back the moment it ends.
        ///
        /// Asked about the parent rather than about whether anything else is attached at all.
        /// Screen readers attach to the console they are reading, so to the people most likely to
        /// be listening to this window it never looks like its own, and a window started from
        /// File Explorer was handed back to Explorer every time. A screen reader only reads; it
        /// is never what started the program.
        /// </summary>
        private static bool HasConsoleToItself()
        {
            var parent = ParentProcessId();
            if (parent == 0)
                return false;

            var processes = new uint[16];
            var count = GetConsoleProcessList(processes, (uint)processes.Length);
            if (count > processes.Length)
            {
                processes = new uint[count + 8];
                count = GetConsoleProcessList(processes, (uint)processes.Length);
            }

            if (count == 0 || count > processes.Length)
                return false;

            for (var i = 0; i < count; i++)
            {
                if (processes[i] == parent)
                    return false;
            }

            return true;
        }

        /// <summary>The id of the process that started this one, or 0 when it cannot be told.</summary>
        private static uint ParentProcessId()
        {
            var info = new ProcessBasicInformation();
            using var self = Process.GetCurrentProcess();
            var status = NtQueryInformationProcess(
                self.Handle,
                0,
                ref info,
                Marshal.SizeOf<ProcessBasicInformation>(),
                out _);

            return status == 0 ? (uint)info.InheritedFromUniqueProcessId.ToUInt64() : 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr ExitStatus;
            public IntPtr PebBaseAddress;
            public UIntPtr AffinityMask;
            public IntPtr BasePriority;
            public UIntPtr UniqueProcessId;
            public UIntPtr InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle,
            int processInformationClass,
            ref ProcessBasicInformation processInformation,
            int processInformationLength,
            out int returnLength);

        private static void Say(string text)
        {
            try
            {
                Console.WriteLine(LocalizationService.Translate(text));
            }
            catch (IOException)
            {
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);
    }
}
