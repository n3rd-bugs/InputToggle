// InputToggleHelper.exe - the ONLY elevated part of InputToggle.
//
// Started solely by the on-demand Scheduled Task \InputToggle\Apply
// (RunLevel Highest), which the installer registers for the installing
// account. It reads the user-writable request file, validates it as untrusted
// input, and enables/disables ONLY Mouse- or Keyboard-class device nodes named
// in it. It is installed to C:\Program Files\InputToggle, where only
// administrators can change it.
//
// Disable is NON-persistent. cfgmgr32.h (SDK 10.0.26100) defines:
//   CM_DISABLE_POLITE    0x0  "Ask the driver"
//   CM_DISABLE_ABSOLUTE  0x1  "Don't ask the driver"
//   CM_DISABLE_HARDWARE  0x2  "Don't ask the driver, and won't be restarteable"
//   CM_DISABLE_UI_NOT_OK 0x4  "Don't popup any veto API"
//   CM_DISABLE_PERSIST   0x8  "Persists through restart by setting
//                              CONFIGFLAG_DISABLED in the registry"
// This helper passes CM_DISABLE_UI_NOT_OK only (never CM_DISABLE_PERSIST), so
// no registry flag is written and a restart always brings the device back.
//
// Build (build.ps1 does this; the .NET Framework 4.x compiler is part of
// Windows):
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo ^
//       /target:winexe /optimize+ /langversion:5 /platform:anycpu ^
//       /out:InputToggleHelper.exe InputToggleHelper.cs
// /target:winexe => no console subsystem, so no console window can ever flash.
// /platform:anycpu (not 32-bit preferred) => a 64-bit process on 64-bit
// Windows, so the SetupAPI fallback below never runs under WOW64.
//
// Language level: C# 5 / .NET Framework 4.x only (no C# 6+ syntax).
//
// Normal run (by the task): no arguments; the request is read from
//   %LOCALAPPDATA%\InputToggle\request.txt  (Environment.SpecialFolder.LocalApplicationData)
// The request must be <= 16 KB, must not be (or sit in) a junction/symlink,
// must open to exactly that path, and must carry issued=<unix seconds> no older
// than 60 s (and at most 5 s in the future), so a stale file is never replayed.
//
// Site blocking (see the SiteBlock class at the end): a request can also
// carry action=siteblock-pin|siteblock-config|siteblock-allow|siteblock-resume.
// The helper keeps the settings in C:\Program Files\InputToggle\siteblock
// (config.txt, status.txt, result.txt: readable by every account, written
// only here) and the PIN hash in its private\ folder (Administrators and
// SYSTEM only). It writes the blocked sites into the Windows hosts file
// between two marker lines and never touches the rest of that file.
//
// Arguments used by the installer's tasks (never by Apply):
//   --siteblock-enforce    apply the saved site-blocking settings now (the
//                          \InputToggle\SiteBlock task runs this as SYSTEM)
//   --siteblock-uninstall  remove the blocked sites from the hosts file and
//                          delete the siteblock folder (the uninstaller;
//                          needs elevation)
//
// Test-only switches. They are honoured ONLY when the environment variable
// INPUTTOGGLE_TEST=1 is set AND the process is NOT elevated; otherwise the
// helper refuses to run (exit 4), so they can never become an elevated
// file-read/write primitive even if the task definition were changed.
//   --validate-only        parse + resolve + validate; never Disable/Enable
//   --request <path>       read the request from <path> instead of LOCALAPPDATA
//   --out <path>           write a one-line result summary to <path>
//   --test-root <dir>      site blocking uses <dir>\hosts, <dir>\siteblock and
//                          <dir>\lists instead of the real ones (no DNS flush)
//
// Exit codes: 0 ok, 1 some device failed (or the hosts file could not be
//             changed), 2 missing/invalid/stale request (or a wrong PIN),
//             3 unexpected error, 4 refused arguments.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace InputToggle
{
    internal static class Helper
    {
        // ---- CfgMgr32 (verified against cfgmgr32.h / cfg.h, SDK 10.0.26100) ----
        private const uint CR_SUCCESS = 0x00000000;
        private const uint CR_BUFFER_SMALL = 0x0000001A;
        private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
        private const uint CM_PROB_DISABLED = 0x00000016;          // 22
        private const uint DN_HAS_PROBLEM = 0x00000400;
        private const uint CM_DISABLE_UI_NOT_OK = 0x00000004;      // no CM_DISABLE_PERSIST(0x8)
        private const uint DEVPROP_TYPE_GUID = 0x0000000D;

        // ---- SetupAPI (enable fallback for a persistently-disabled device) ----
        private const uint DIF_PROPERTYCHANGE = 0x00000012;
        private const uint DICS_ENABLE = 0x00000001;
        private const uint DICS_FLAG_GLOBAL = 0x00000001;
        private const uint DICS_FLAG_CONFIGSPECIFIC = 0x00000002;

        private static readonly Guid GUID_MOUSE =
            new Guid("4d36e96f-e325-11ce-bfc1-08002be10318");
        private static readonly Guid GUID_KEYBOARD =
            new Guid("4d36e96b-e325-11ce-bfc1-08002be10318");

        private const int MAX_DEVICE_LINES = 32;
        private const int MAX_ID_LEN = 400;
        private const int MAX_REQUEST_BYTES = 16384;
        private const int MAX_REQUEST_LINES = 160;    // a site-blocking request lists up to 100 sites
        private const long MAX_AGE_SECONDS = 60;
        private const long MAX_FUTURE_SECONDS = 5;
        private const int STATUS_WAIT_MS = 2000;

        internal const int EXIT_OK = 0;
        internal const int EXIT_DEVICE_FAILED = 1;
        internal const int EXIT_BAD_REQUEST = 2;
        internal const int EXIT_FATAL = 3;
        internal const int EXIT_REFUSED = 4;

        private enum DevState { Enabled, Disabled, Unknown }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_CLASSINSTALL_HEADER
        {
            public uint cbSize;
            public uint InstallFunction;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_PROPCHANGE_PARAMS
        {
            public SP_CLASSINSTALL_HEADER ClassInstallHeader;
            public uint StateChange;
            public uint Scope;
            public uint HwProfile;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY propertyKey,
            out uint propertyType, [Out] byte[] propertyBuffer, ref uint propertyBufferSize, uint ulFlags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiOpenDeviceInfoW(IntPtr deviceInfoSet, string deviceInstanceId,
            IntPtr hwndParent, uint openFlags, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiSetClassInstallParamsW(IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData, ref SP_PROPCHANGE_PARAMS classInstallParams, uint size);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile,
            [Out] StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        // DEVPKEY_Device_ClassGuid {a45c254e-df1c-4efd-8020-67d146a850e0} 10
        private static DEVPROPKEY DevpkeyClassGuid()
        {
            DEVPROPKEY k = new DEVPROPKEY();
            k.fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
            k.pid = 10;
            return k;
        }

        private static string logPath = null;   // null until resolved; may stay null
        private static string outPath = null;   // set only when test switches are allowed

        private static int Main(string[] args)
        {
            bool validateOnly = false;
            string requestOverride = null;
            string outOverride = null;
            string testRoot = null;
            bool enforce = false;
            bool uninstall = false;
            bool testSwitch = false;
            bool badArgs = false;
            try
            {
                ResolveLogPath();
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (a == "--validate-only") { validateOnly = true; testSwitch = true; }
                    else if (a == "--request" && i + 1 < args.Length) { requestOverride = args[++i]; testSwitch = true; }
                    else if (a == "--out" && i + 1 < args.Length) { outOverride = args[++i]; testSwitch = true; }
                    else if (a == "--test-root" && i + 1 < args.Length) { testRoot = args[++i]; testSwitch = true; }
                    else if (a == "--siteblock-enforce") enforce = true;
                    else if (a == "--siteblock-uninstall") uninstall = true;
                    else badArgs = true;
                }
                if (enforce && uninstall) badArgs = true;
                if ((enforce || uninstall) && (validateOnly || requestOverride != null)) badArgs = true;
                if (badArgs)
                {
                    Log("REFUSED unknown arguments");
                    return EXIT_REFUSED;
                }
                if (testSwitch)
                {
                    if (!TestSwitchesAllowed())
                    {
                        Log("REFUSED test-only switches outside an unelevated INPUTTOGGLE_TEST=1 run");
                        return EXIT_REFUSED;
                    }
                    outPath = outOverride;
                }
                SiteBlock.Init(testRoot);

                if (enforce)
                {
                    string summaryEnforce;
                    int rcEnforce = SiteBlock.EnforceCommand(out summaryEnforce);
                    WriteOut(summaryEnforce);
                    return rcEnforce;
                }
                if (uninstall)
                {
                    if (testRoot == null && !IsElevated())
                    {
                        Log("REFUSED --siteblock-uninstall needs elevation");
                        return EXIT_REFUSED;
                    }
                    string summaryUninstall;
                    int rcUninstall = SiteBlock.UninstallCommand(out summaryUninstall);
                    WriteOut(summaryUninstall);
                    return rcUninstall;
                }

                string requestFile = requestOverride;
                if (String.IsNullOrEmpty(requestFile))
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    requestFile = Path.Combine(Path.Combine(local, "InputToggle"), "request.txt");
                }

                string text;
                string why;
                if (!ReadRequestFile(requestFile, out text, out why))
                {
                    Log("ERROR " + why);
                    WriteOut("ERROR " + why);
                    return EXIT_BAD_REQUEST;
                }

                string action;
                List<string> ids;
                List<KeyValuePair<string, string>> fields;
                List<string> skipped;
                long issued;
                string bad = ParseRequest(text, out action, out ids, out fields, out skipped, out issued);
                foreach (string s in skipped) Log("SKIP " + s);
                if (bad != null)
                {
                    Log("ERROR invalid request: " + bad);
                    WriteOut("ERROR " + bad);
                    return EXIT_BAD_REQUEST;
                }
                long age;
                if (!IsFresh(issued, out age))
                {
                    Log("ERROR stale request (age " + age.ToString(CultureInfo.InvariantCulture) + " s)");
                    WriteOut("ERROR stale-request");
                    return EXIT_BAD_REQUEST;
                }

                if (SiteBlock.IsAction(action))
                {
                    if (validateOnly || ids.Count > 0)
                    {
                        Log("ERROR a site-blocking request has no devices and no validate-only mode");
                        WriteOut("ERROR bad-siteblock-request");
                        return EXIT_BAD_REQUEST;
                    }
                    string summarySite;
                    int rcSite = SiteBlock.RequestCommand(action, fields, out summarySite);
                    WriteOut(summarySite);
                    return rcSite;
                }
                foreach (KeyValuePair<string, string> f in fields)
                    Log("SKIP key '" + f.Key + "' is not used by action=" + action);

                Log("START action=" + action + " devices=" + ids.Count.ToString(CultureInfo.InvariantCulture)
                    + " age=" + age.ToString(CultureInfo.InvariantCulture) + "s"
                    + (validateOnly ? " (validate-only)" : ""));

                int okCount = 0, skipCount = 0, failCount = 0;
                StringBuilder summary = new StringBuilder();
                summary.Append("action=").Append(action);

                foreach (string id in ids)
                {
                    uint devinst;
                    uint cr = CM_Locate_DevNodeW(out devinst, id, CM_LOCATE_DEVNODE_NORMAL);
                    if (cr != CR_SUCCESS)
                    {
                        Log("SKIP locate failed cr=0x" + cr.ToString("X") + " id=" + id);
                        skipCount++;
                        continue;
                    }
                    Guid classGuid;
                    if (!TryGetClassGuid(devinst, out classGuid) ||
                        (classGuid != GUID_MOUSE && classGuid != GUID_KEYBOARD))
                    {
                        Log("SKIP not a Mouse/Keyboard class devnode id=" + id);
                        skipCount++;
                        continue;
                    }

                    if (validateOnly)
                    {
                        Log("VALIDATE ok class=" + (classGuid == GUID_MOUSE ? "Mouse" : "Keyboard") + " id=" + id);
                        okCount++;
                        continue;
                    }

                    bool done;
                    if (action == "disable") done = DoDisable(devinst, id);
                    else done = DoEnable(devinst, id);
                    if (done) okCount++; else failCount++;
                }

                summary.Append(" ok=").Append(okCount).Append(" skipped=").Append(skipCount)
                       .Append(" failed=").Append(failCount);
                if (validateOnly) summary.Insert(0, "VALIDATE ");
                Log("DONE " + summary.ToString());
                WriteOut(summary.ToString());
                return failCount == 0 ? EXIT_OK : EXIT_DEVICE_FAILED;
            }
            catch (Exception ex)
            {
                try { Log("FATAL " + ex.GetType().Name + ": " + ex.Message); } catch { }
                try { WriteOut("FATAL " + ex.GetType().Name); } catch { }
                return EXIT_FATAL;
            }
        }

        // ---- test-switch gate ---------------------------------------------
        private static bool TestSwitchesAllowed()
        {
            string v = Environment.GetEnvironmentVariable("INPUTTOGGLE_TEST");
            if (v != "1") return false;
            return !IsElevated();
        }

        internal static bool IsElevated()
        {
            try
            {
                WindowsPrincipal p = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                return p.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return true;   // unknown: treat as elevated (refuse test switches)
            }
        }

        // ---- reading the (untrusted) request file --------------------------
        private static bool ReadRequestFile(string path, out string text, out string why)
        {
            text = null;
            why = null;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { why = "request-path-invalid"; return false; }
            try
            {
                if (!File.Exists(full)) { why = "request-not-found"; return false; }
                string dir = Path.GetDirectoryName(full);
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    why = "request-is-reparse-point"; return false;
                }
                if (!String.IsNullOrEmpty(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    why = "request-dir-is-reparse-point"; return false;
                }
                using (FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read,
                                                      FileShare.Read | FileShare.Delete))
                {
                    // A junction or symlink anywhere on the way changes the
                    // final path of the handle we actually opened.
                    string final = FinalPath(fs.SafeFileHandle);
                    if (final == null || !String.Equals(final, full, StringComparison.OrdinalIgnoreCase))
                    {
                        why = "request-path-mismatch"; return false;
                    }
                    if (fs.Length > MAX_REQUEST_BYTES) { why = "request-too-large"; return false; }
                    byte[] buf = new byte[MAX_REQUEST_BYTES + 1];
                    int total = 0;
                    int n;
                    while (total < buf.Length && (n = fs.Read(buf, total, buf.Length - total)) > 0)
                        total += n;
                    if (total > MAX_REQUEST_BYTES) { why = "request-too-large"; return false; }
                    text = new UTF8Encoding(false, false).GetString(buf, 0, total);
                }
                return true;
            }
            catch (Exception ex)
            {
                why = "request-unreadable " + ex.GetType().Name;
                return false;
            }
        }

        private static string FinalPath(SafeFileHandle h)
        {
            StringBuilder sb = new StringBuilder(1024);
            uint n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
            if (n == 0 || n >= sb.Capacity) return null;
            string s = sb.ToString();
            if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + s.Substring(8);
            if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) return s.Substring(4);
            return s;
        }

        // ---- request parsing (untrusted input) ----------------------------
        // Returns null when the request is usable, else a short reason. Skipped
        // lines are described by number and length only: their text is never
        // logged, so the log cannot be used to read another file.
        // Site-blocking keys (a fixed set, see SiteBlock.IsFieldKey) are
        // returned in fields, in order, for the action to check.
        private static string ParseRequest(string text, out string action, out List<string> ids,
                                           out List<KeyValuePair<string, string>> fields,
                                           out List<string> skipped, out long issued)
        {
            action = null;
            ids = new List<string>();
            fields = new List<KeyValuePair<string, string>>();
            skipped = new List<string>();
            issued = -1;
            string[] lines = text.Split('\n');
            int used = 0;
            for (int ln = 0; ln < lines.Length; ln++)
            {
                string line = lines[ln].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                used++;
                if (used > MAX_REQUEST_LINES) return "too-many-lines";
                string pos = "line " + (ln + 1).ToString(CultureInfo.InvariantCulture)
                    + " (" + line.Length.ToString(CultureInfo.InvariantCulture) + " chars)";
                int eq = line.IndexOf('=');
                if (eq < 0) { skipped.Add(pos + ": malformed"); continue; }
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                if (k == "action")
                {
                    action = v.ToLowerInvariant();
                }
                else if (k == "issued")
                {
                    long t;
                    if (v.Length > 0 && v.Length <= 12 && IsDigits(v) &&
                        long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out t))
                        issued = t;
                    else
                        skipped.Add(pos + ": invalid issued value");
                }
                else if (k == "device")
                {
                    if (ids.Count >= MAX_DEVICE_LINES) skipped.Add(pos + ": more than 32 devices");
                    else if (!ValidInstanceId(v)) skipped.Add(pos + ": invalid instance id");
                    else ids.Add(v);
                }
                else if (SiteBlock.IsFieldKey(k))
                {
                    fields.Add(new KeyValuePair<string, string>(k, v));
                }
                else skipped.Add(pos + ": unknown key");
            }
            if (action != "disable" && action != "enable" && !SiteBlock.IsAction(action)) return "bad-action";
            if (issued < 0) return "missing-issued";
            return null;
        }

        private static bool IsDigits(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] < '0' || s[i] > '9') return false;
            return true;
        }

        private static bool IsFresh(long issued, out long age)
        {
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long now = (long)(DateTime.UtcNow - epoch).TotalSeconds;
            age = now - issued;
            return issued >= now - MAX_AGE_SECONDS && issued <= now + MAX_FUTURE_SECONDS;
        }

        private static bool ValidInstanceId(string s)
        {
            if (s == null) return false;
            if (s.Length < 1 || s.Length > MAX_ID_LEN) return false;
            if (s.IndexOf('\\') < 0) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') ||
                          c == '\\' || c == '&' || c == '_' || c == '.' ||
                          c == '#' || c == '-' || c == '{' || c == '}' ||
                          c == '+' || c == ',';
                if (!ok) return false;
            }
            return true;
        }

        // ---- disable / enable ---------------------------------------------
        private static bool DoDisable(uint devinst, string id)
        {
            // NON-persistent on purpose: no CM_DISABLE_PERSIST (0x8). A restart
            // re-enables the device because CONFIGFLAG_DISABLED is never set.
            uint cr = CM_Disable_DevNode(devinst, CM_DISABLE_UI_NOT_OK);
            if (cr != CR_SUCCESS)
            {
                Log("FAIL disable cr=0x" + cr.ToString("X") + " id=" + id);
                return false;
            }
            uint prob;
            DevState s = ReadState(id, out prob);
            Log("OK disable id=" + id + " state=" + s.ToString() + " problem="
                + prob.ToString(CultureInfo.InvariantCulture));
            return true;
        }

        private static bool DoEnable(uint devinst, string id)
        {
            uint prob = 0;
            uint cr = CM_Enable_DevNode(devinst, 0);
            DevState s;
            if (cr == CR_SUCCESS)
            {
                // give the stack time to restart before judging the result
                s = WaitWhileDisabled(id, STATUS_WAIT_MS, out prob);
                if (s == DevState.Enabled)
                {
                    Log("OK enable id=" + id);
                    return true;
                }
                if (s == DevState.Unknown)
                {
                    Log("FAIL enable id=" + id + " (status unreadable after CM_Enable_DevNode)");
                    return false;
                }
            }
            else
            {
                Log("WARN CM_Enable_DevNode cr=0x" + cr.ToString("X") + " id=" + id);
            }

            // Still disabled (or the call failed): likely a persistent disable
            // set elsewhere. Clear it with the documented SetupAPI property change.
            Log("INFO still disabled (problem=" + prob.ToString(CultureInfo.InvariantCulture)
                + "); trying SetupDiChangeState id=" + id);
            if (!SetupDiEnable(id))
            {
                Log("FAIL enable id=" + id + " (SetupAPI fallback failed)");
                return false;
            }
            s = WaitWhileDisabled(id, STATUS_WAIT_MS, out prob);
            if (s == DevState.Enabled)
            {
                Log("OK enable-via-setupapi id=" + id);
                return true;
            }
            Log("FAIL enable id=" + id + " state=" + s.ToString() + " problem="
                + prob.ToString(CultureInfo.InvariantCulture));
            return false;
        }

        // Re-locates the devnode on every read (it restarts while being enabled).
        private static DevState ReadState(string id, out uint prob)
        {
            prob = 0;
            uint dn;
            if (CM_Locate_DevNodeW(out dn, id, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                return DevState.Unknown;
            uint st, pr;
            if (CM_Get_DevNode_Status(out st, out pr, dn, 0) != CR_SUCCESS)
                return DevState.Unknown;
            prob = pr;
            if ((st & DN_HAS_PROBLEM) != 0 && pr == CM_PROB_DISABLED) return DevState.Disabled;
            return DevState.Enabled;
        }

        private static DevState WaitWhileDisabled(string id, int timeoutMs, out uint prob)
        {
            int waited = 0;
            while (true)
            {
                DevState s = ReadState(id, out prob);
                if (s == DevState.Enabled) return s;
                if (waited >= timeoutMs) return s;
                Thread.Sleep(100);
                waited += 100;
            }
        }

        private static bool SetupDiEnable(string id)
        {
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return false;
            try
            {
                SP_DEVINFO_DATA did = new SP_DEVINFO_DATA();
                did.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                if (!SetupDiOpenDeviceInfoW(set, id, IntPtr.Zero, 0, ref did))
                {
                    Log("WARN SetupDiOpenDeviceInfo gle=" + Marshal.GetLastWin32Error());
                    return false;
                }
                // GLOBAL first, then CONFIGSPECIFIC (as devcon does); stop at the
                // first one that works so the stack is restarted only once.
                uint[] scopes = new uint[] { DICS_FLAG_GLOBAL, DICS_FLAG_CONFIGSPECIFIC };
                for (int s = 0; s < scopes.Length; s++)
                {
                    SP_PROPCHANGE_PARAMS pcp = new SP_PROPCHANGE_PARAMS();
                    pcp.ClassInstallHeader.cbSize = (uint)Marshal.SizeOf(typeof(SP_CLASSINSTALL_HEADER));
                    pcp.ClassInstallHeader.InstallFunction = DIF_PROPERTYCHANGE;
                    pcp.StateChange = DICS_ENABLE;
                    pcp.Scope = scopes[s];
                    pcp.HwProfile = 0;
                    if (!SetupDiSetClassInstallParamsW(set, ref did, ref pcp,
                            (uint)Marshal.SizeOf(typeof(SP_PROPCHANGE_PARAMS))))
                    {
                        Log("WARN SetupDiSetClassInstallParams scope=" + scopes[s]
                            + " gle=" + Marshal.GetLastWin32Error());
                        continue;
                    }
                    if (SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref did))
                        return true;
                    Log("WARN SetupDiCallClassInstaller scope=" + scopes[s]
                        + " gle=" + Marshal.GetLastWin32Error());
                }
                return false;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        private static bool TryGetClassGuid(uint devinst, out Guid classGuid)
        {
            classGuid = Guid.Empty;
            DEVPROPKEY key = DevpkeyClassGuid();
            uint type = 0;
            uint size = 0;
            uint cr = CM_Get_DevNode_PropertyW(devinst, ref key, out type, null, ref size, 0);
            if (cr != CR_BUFFER_SMALL || size != 16) return false;
            byte[] buf = new byte[size];
            cr = CM_Get_DevNode_PropertyW(devinst, ref key, out type, buf, ref size, 0);
            if (cr != CR_SUCCESS || type != DEVPROP_TYPE_GUID || size != 16) return false;
            classGuid = new Guid(buf);
            return true;
        }

        // ---- logging (Program Files only; never a user-writable path) ------
        private static void ResolveLogPath()
        {
            try
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string dir = Path.Combine(Path.Combine(pf, "InputToggle"), "logs");
                if (Directory.Exists(dir)) logPath = Path.Combine(dir, "helper.log");
            }
            catch { logPath = null; }
        }

        internal static void Log(string msg)
        {
            if (logPath == null) return;
            try
            {
                FileInfo fi = new FileInfo(logPath);
                if (fi.Exists && fi.Length > (1 << 20))
                {
                    string bak = logPath + ".1";
                    if (File.Exists(bak)) File.Delete(bak);
                    File.Move(logPath, bak);
                }
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    + " " + msg + Environment.NewLine;
                File.AppendAllText(logPath, line, new UTF8Encoding(false));
            }
            catch { /* never fall back to a user-writable location */ }
        }

        private static void WriteOut(string summary)
        {
            if (String.IsNullOrEmpty(outPath)) return;    // test runs only
            try { File.WriteAllText(outPath, summary + Environment.NewLine, new UTF8Encoding(false)); }
            catch { }
        }
    }

    // =====================================================================
    // Site blocking through the Windows hosts file.
    //
    // Files (a test run uses --test-root <dir> instead):
    //   C:\Program Files\InputToggle\siteblock\config.txt    the settings
    //   C:\Program Files\InputToggle\siteblock\status.txt    what is applied now
    //   C:\Program Files\InputToggle\siteblock\result.txt    answer to the last request
    //   C:\Program Files\InputToggle\siteblock\private\pin.txt   PIN hash and
    //                                                        wrong-PIN count
    //   C:\Program Files\InputToggle\lists\<name>.txt         site lists (installed)
    //   <DataBasePath>\hosts                                 usually
    //                                                        C:\Windows\System32\drivers\etc\hosts
    // siteblock\ inherits the Program Files permissions (every account reads,
    // administrators write). private\ is limited to Administrators and SYSTEM,
    // so nobody else can read the PIN hash and try all 10,000 PINs offline;
    // online guesses are limited to 5, then one per 15 minutes.
    //
    // A request changes the settings only with the right PIN, except
    // siteblock-resume (ends an "allow for a while"), which only makes
    // blocking stricter. The first PIN can be set without one.
    // =====================================================================
    internal static class SiteBlock
    {
        internal const string BEGIN = "# >>> InputToggle site blocking (managed by InputToggle, do not edit) >>>";
        internal const string END = "# <<< InputToggle site blocking <<<";
        private const string BOM_LATIN1 = "\u00EF\u00BB\u00BF";         // EF BB BF read as Latin-1

        private const int PIN_ITERATIONS = 100000;
        private const int PIN_HASH_BYTES = 20;
        private const int PIN_SALT_BYTES = 16;
        private const int MAX_WRONG_PINS = 5;
        private const long LOCK_SECONDS = 15 * 60;
        private const int MAX_SITES = 100;
        private const int MAX_LIST_SITES = 1000;
        private const int MAX_ALLOW_MINUTES = 24 * 60;
        private const long MAX_HOSTS_BYTES = 64L * 1024 * 1024;
        private const int LOCK_WAIT_MS = 30000;
        private const int LOCK_POLL_MS = 100;
        private const int IO_RETRIES = 20;
        private const int IO_RETRY_MS = 250;

        private static readonly string[] ACTIONS =
            { "siteblock-pin", "siteblock-config", "siteblock-allow", "siteblock-resume" };
        private static readonly string[] DAYS = { "mon", "tue", "wed", "thu", "fri", "sat", "sun" };
        private static readonly string[] FIELD_KEYS =
            { "id", "pin", "new_pin", "mode", "list", "site", "minutes",
              "mon", "tue", "wed", "thu", "fri", "sat", "sun" };
        private static readonly string[] LISTS = { "ai-chatbots" };

        // Windows Defender reports hosts entries for Microsoft's own domains as
        // a hijack (SettingsModifier:Win32/HostsFileHijack) and can reset the
        // whole hosts file, so these domains are never written there.
        internal static readonly string[] PROTECTED = {
            "microsoft.com", "microsoftonline.com", "windows.com", "windows.net",
            "windowsupdate.com", "live.com", "msn.com", "bing.com", "office.com",
            "office.net", "skype.com", "msftconnecttest.com", "msftncsi.com",
            "azure.com", "azureedge.net", "xboxlive.com" };

        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);   // byte <-> char 1:1
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private static string stateDir;
        private static string privateDir;
        private static string hostsPath;
        private static string listsDir;
        private static bool testMode;

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        private static extern bool DnsFlushResolverCache();

        private sealed class Config
        {
            public string Mode = "off";
            public string[] Windows = new string[7];     // "HH:MM-HH:MM" or null, Monday first
            public List<string> Lists = new List<string>();
            public List<string> Sites = new List<string>();
            public long AllowUntil = 0;
        }

        private sealed class PinState
        {
            public bool Set;            // pin.txt exists (even if damaged)
            public bool Damaged;        // pin.txt exists but cannot be used
            public int Iterations = PIN_ITERATIONS;
            public byte[] Salt;
            public byte[] Hash;
            public int Fails;
            public long FailTime;
        }

        // ---- setup ---------------------------------------------------------
        internal static void Init(string testRoot)
        {
            if (testRoot != null)
            {
                string root = Path.GetFullPath(testRoot);
                testMode = true;
                stateDir = Path.Combine(root, "siteblock");
                hostsPath = Path.Combine(root, "hosts");
                listsDir = Path.Combine(root, "lists");
            }
            else
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string app = Path.Combine(pf, "InputToggle");
                stateDir = Path.Combine(app, "siteblock");
                listsDir = Path.Combine(app, "lists");
                hostsPath = SystemHostsPath();
            }
            privateDir = Path.Combine(stateDir, "private");
        }

        // The folder Windows reads hosts from (Tcpip DataBasePath, normally
        // %SystemRoot%\System32\drivers\etc).
        private static string SystemHostsPath()
        {
            string dir = null;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(
                           @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("DataBasePath");
                        if (v is string) dir = ((string)v).Trim();
                    }
                }
            }
            catch { dir = null; }
            if (String.IsNullOrEmpty(dir) || !Path.IsPathRooted(dir) || dir.StartsWith(@"\\", StringComparison.Ordinal))
                dir = Path.Combine(Environment.SystemDirectory, @"drivers\etc");
            return Path.Combine(dir, "hosts");
        }

        internal static bool IsAction(string action)
        {
            return action != null && Array.IndexOf(ACTIONS, action) >= 0;
        }

        internal static bool IsFieldKey(string key)
        {
            return Array.IndexOf(FIELD_KEYS, key) >= 0;
        }

        private static long Now()
        {
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return (long)(DateTime.UtcNow - epoch).TotalSeconds;
        }

        private static string L(long v)
        {
            return v.ToString(CultureInfo.InvariantCulture);
        }

        // ---- validation ----------------------------------------------------
        // Lower-case ASCII host name with at least two labels and a top-level
        // label that is not all digits (so never an IP address).
        internal static bool ValidDomain(string d)
        {
            if (d == null || d.Length < 3 || d.Length > 253) return false;
            string[] labels = d.Split('.');
            if (labels.Length < 2) return false;
            foreach (string lab in labels)
            {
                if (lab.Length < 1 || lab.Length > 63) return false;
                if (lab[0] == '-' || lab[lab.Length - 1] == '-') return false;
                foreach (char c in lab)
                    if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
            }
            string tld = labels[labels.Length - 1];
            foreach (char c in tld)
                if (c >= 'a' && c <= 'z') return true;
            return false;
        }

        internal static bool IsProtected(string d)
        {
            foreach (string p in PROTECTED)
                if (d == p || d.EndsWith("." + p, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool ValidPin(string pin)
        {
            if (pin == null || pin.Length != 4) return false;
            foreach (char c in pin)
                if (c < '0' || c > '9') return false;
            return true;
        }

        private static bool ValidId(string id)
        {
            if (id == null || id.Length < 8 || id.Length > 32) return false;
            foreach (char c in id)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        private static bool TryLong(string v, out long n)
        {
            n = 0;
            if (v == null || v.Length == 0 || v.Length > 12) return false;
            foreach (char c in v)
                if (c < '0' || c > '9') return false;
            return long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        }

        // "HH:MM-HH:MM"; the end may be 24:00. An end at or before the start
        // means the window runs past midnight. Start == end is refused.
        internal static bool ParseWindow(string v, out int start, out int end)
        {
            start = -1;
            end = -1;
            if (v == null || v.Length != 11 || v[5] != '-') return false;
            if (!ParseTime(v.Substring(0, 5), out start) || !ParseTime(v.Substring(6, 5), out end))
                return false;
            return start < 1440 && start != end;
        }

        private static bool ParseTime(string t, out int minutes)
        {
            minutes = -1;
            if (t.Length != 5 || t[2] != ':') return false;
            int[] pos = { 0, 1, 3, 4 };
            foreach (int i in pos)
                if (t[i] < '0' || t[i] > '9') return false;
            int h = (t[0] - '0') * 10 + (t[1] - '0');
            int m = (t[3] - '0') * 10 + (t[4] - '0');
            if (m > 59 || h > 24 || (h == 24 && m != 0)) return false;
            minutes = h * 60 + m;
            return true;
        }

        // Sets one settings key on c; null when accepted, else a short reason.
        private static string SetConfigKey(Config c, string k, string v)
        {
            int day = Array.IndexOf(DAYS, k);
            if (day >= 0)
            {
                if (v.Length == 0) { c.Windows[day] = null; return null; }
                int s, e;
                if (!ParseWindow(v, out s, out e)) return "bad-time-" + k;
                c.Windows[day] = v;
                return null;
            }
            if (k == "mode")
            {
                if (v != "off" && v != "always" && v != "schedule") return "bad-mode";
                c.Mode = v;
                return null;
            }
            if (k == "list")
            {
                if (Array.IndexOf(LISTS, v) < 0) return "unknown-list";
                if (!c.Lists.Contains(v)) c.Lists.Add(v);
                return null;
            }
            if (k == "site")
            {
                string d = v.ToLowerInvariant();
                if (!ValidDomain(d)) return "bad-site";
                if (IsProtected(d)) return "protected-site";
                if (c.Sites.Contains(d)) return null;
                if (c.Sites.Count >= MAX_SITES) return "too-many-sites";
                c.Sites.Add(d);
                return null;
            }
            if (k == "allow_until")
            {
                long t;
                if (!TryLong(v, out t)) return "bad-allow-until";
                c.AllowUntil = t;
                return null;
            }
            return "unknown-key";
        }

        // ---- settings file -------------------------------------------------
        private static Config LoadConfig()
        {
            Config c = new Config();
            string path = Path.Combine(stateDir, "config.txt");
            if (!File.Exists(path)) return c;
            int ignored = 0;
            foreach (string raw in File.ReadAllLines(path, Utf8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq < 0) { ignored++; continue; }
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                if (k == "v") continue;
                if (SetConfigKey(c, k, v) != null) ignored++;
            }
            if (ignored > 0) Helper.Log("WARN config.txt: " + L(ignored) + " line(s) ignored");
            return c;
        }

        private static void SaveConfig(Config c)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# InputToggle site blocking settings, written by InputToggleHelper.exe.\r\n");
            sb.Append("# Change them in InputToggle (tray menu > Site blocking...). Changes need the PIN.\r\n");
            sb.Append("v=1\r\n");
            sb.Append("mode=").Append(c.Mode).Append("\r\n");
            for (int d = 0; d < 7; d++)
                sb.Append(DAYS[d]).Append('=').Append(c.Windows[d] ?? "").Append("\r\n");
            foreach (string l in c.Lists) sb.Append("list=").Append(l).Append("\r\n");
            foreach (string s in c.Sites) sb.Append("site=").Append(s).Append("\r\n");
            sb.Append("allow_until=").Append(L(c.AllowUntil)).Append("\r\n");
            WriteAtomic(Path.Combine(stateDir, "config.txt"), Utf8.GetBytes(sb.ToString()));
        }

        // ---- when to block ---------------------------------------------------
        private static bool InWindow(Config c, DateTime local)
        {
            int day = ((int)local.DayOfWeek + 6) % 7;          // Monday = 0
            int m = local.Hour * 60 + local.Minute;
            int s, e;
            string w = c.Windows[day];
            if (w != null && ParseWindow(w, out s, out e))
            {
                if (e > s) { if (m >= s && m < e) return true; }
                else if (m >= s) return true;                  // runs past midnight
            }
            string y = c.Windows[(day + 6) % 7];               // yesterday's, past midnight
            if (y != null && ParseWindow(y, out s, out e) && e <= s && m < e) return true;
            return false;
        }

        private static bool Wanted(Config c, DateTime local, long unix, out string reason)
        {
            if (c.Mode == "always")
            {
                reason = "always";
            }
            else if (c.Mode == "schedule")
            {
                if (!InWindow(c, local)) { reason = "outside-schedule"; return false; }
                reason = "schedule";
            }
            else
            {
                reason = "off";
                return false;
            }
            if (c.AllowUntil > unix) { reason = "allowed"; return false; }
            return true;
        }

        // Unix time of the next minute at which blocking starts or stops
        // (looked for up to 8 days ahead), or 0 when nothing changes. It steps
        // through real minutes and turns each into local time, so a
        // daylight-saving change in between still gives the right moment.
        private static long NextChange(Config c, DateTime local, long unix)
        {
            string r;
            bool now = Wanted(c, local, unix, out r);
            long baseUnix = unix - (unix % 60);
            DateTime baseUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(baseUnix);
            for (int i = 1; i <= 8 * 1440; i++)
            {
                long t = baseUnix + 60L * i;
                if (Wanted(c, baseUtc.AddMinutes(i).ToLocalTime(), t, out r) != now) return t;
            }
            return 0;
        }

        // ---- which host names ------------------------------------------------
        private static List<string> LoadList(string name, List<string> problems)
        {
            List<string> r = new List<string>();
            string path = Path.Combine(listsDir, name + ".txt");
            if (!File.Exists(path)) { problems.Add("list-missing-" + name); return r; }
            int skipped = 0;
            foreach (string raw in File.ReadAllLines(path, Utf8))
            {
                string line = raw;
                int hash = line.IndexOf('#');
                if (hash >= 0) line = line.Substring(0, hash);
                line = line.Trim().ToLowerInvariant();
                if (line.Length == 0) continue;
                if (!ValidDomain(line) || IsProtected(line)) { skipped++; continue; }
                if (r.Count >= MAX_LIST_SITES) { skipped++; continue; }
                r.Add(line);
            }
            if (skipped > 0) problems.Add("list-entries-skipped-" + name);
            return r;
        }

        // Every site, plus www.<site> for a two-label site (example.com).
        private static List<string> HostNames(Config c, List<string> problems, out int sites)
        {
            List<string> bases = new List<string>();
            Dictionary<string, bool> seen = new Dictionary<string, bool>();
            foreach (string l in c.Lists)
                foreach (string d in LoadList(l, problems))
                    if (!seen.ContainsKey(d)) { seen[d] = true; bases.Add(d); }
            foreach (string s in c.Sites)
                if (!seen.ContainsKey(s)) { seen[s] = true; bases.Add(s); }
            sites = bases.Count;
            List<string> names = new List<string>();
            foreach (string d in bases)
            {
                names.Add(d);
                string www = "www." + d;
                if (d.Split('.').Length == 2 && !seen.ContainsKey(www))
                {
                    seen[www] = true;
                    names.Add(www);
                }
            }
            return names;
        }

        // ---- the hosts file ----------------------------------------------------
        // Removes every InputToggle block and nothing else: the marker lines
        // and the "0.0.0.0 name" / ":: name" entries between them. Any other
        // line someone added inside a block is kept. A block whose end marker
        // is missing ends at its first line that is not an entry.
        internal static string StripBlock(string text)
        {
            // a hosts file saved as UTF-8 with a byte order mark (read as
            // Latin-1): keep the mark, but not in front of the first line
            if (text.StartsWith(BOM_LATIN1, StringComparison.Ordinal))
                return BOM_LATIN1 + StripBlock(text.Substring(BOM_LATIN1.Length));
            List<string> lines = new List<string>();      // with their line ends
            int i = 0;
            while (i < text.Length)
            {
                int nl = text.IndexOf('\n', i);
                int end = nl < 0 ? text.Length : nl + 1;
                lines.Add(text.Substring(i, end - i));
                i = end;
            }
            StringBuilder sb = new StringBuilder(text.Length);
            int n = 0;
            while (n < lines.Count)
            {
                if (lines[n].Trim() != BEGIN)
                {
                    sb.Append(lines[n]);
                    n++;
                    continue;
                }
                int close = -1;
                for (int j = n + 1; j < lines.Count; j++)
                {
                    string c = lines[j].Trim();
                    if (c == END) { close = j; break; }
                    if (c == BEGIN) break;
                }
                n++;                                        // the BEGIN line
                if (close >= 0)
                {
                    for (; n < close; n++)
                        if (!IsEntryLine(lines[n].Trim())) sb.Append(lines[n]);
                    n = close + 1;                          // the END line
                }
                else
                {
                    while (n < lines.Count && IsEntryLine(lines[n].Trim())) n++;
                }
            }
            return sb.ToString();
        }

        private static bool IsEntryLine(string core)
        {
            string rest;
            if (core.StartsWith("0.0.0.0 ", StringComparison.Ordinal)) rest = core.Substring(8);
            else if (core.StartsWith(":: ", StringComparison.Ordinal)) rest = core.Substring(3);
            else return false;
            return ValidDomain(rest.Trim());
        }

        internal static string WithBlock(string stripped, List<string> names)
        {
            StringBuilder sb = new StringBuilder(stripped);
            if (sb.Length > 0 && sb[sb.Length - 1] != '\n' && stripped != BOM_LATIN1) sb.Append("\r\n");
            sb.Append(BEGIN).Append("\r\n");
            foreach (string n in names)
            {
                sb.Append("0.0.0.0 ").Append(n).Append("\r\n");
                sb.Append(":: ").Append(n).Append("\r\n");
            }
            sb.Append(END).Append("\r\n");
            return sb.ToString();
        }

        // null when the hosts file now holds exactly these entries (changed:
        // whether it had to be rewritten), else a short error code.
        private static string ApplyHosts(List<string> names, out bool changed)
        {
            changed = false;
            bool exists = File.Exists(hostsPath);
            string text = "";
            if (exists)
            {
                byte[] data;
                string err = ReadShared(hostsPath, out data);
                if (err != null) return err;
                text = Latin1.GetString(data);
            }
            string stripped = StripBlock(text);
            string wanted = names.Count > 0 ? WithBlock(stripped, names) : stripped;
            if (wanted == text) return null;
            if (!exists && wanted.Length == 0) return null;
            string werr = WriteHosts(Latin1.GetBytes(wanted), exists);
            if (werr != null) return werr;
            changed = true;
            return null;
        }

        private static string ReadShared(string path, out byte[] data)
        {
            data = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                          FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length > MAX_HOSTS_BYTES) return "hosts-too-large";
                        byte[] buf = new byte[fs.Length];
                        int total = 0;
                        int n;
                        while (total < buf.Length && (n = fs.Read(buf, total, buf.Length - total)) > 0)
                            total += n;
                        if (total != buf.Length)
                        {
                            byte[] shorter = new byte[total];
                            Array.Copy(buf, shorter, total);
                            buf = shorter;
                        }
                        data = buf;
                    }
                    return null;
                }
                catch (UnauthorizedAccessException)
                {
                    return "hosts-access-denied";
                }
                catch (IOException ex)
                {
                    if (attempt >= IO_RETRIES) return "hosts-unreadable-" + ex.GetType().Name;
                    Thread.Sleep(IO_RETRY_MS);
                }
            }
        }

        // Writes a new file next to hosts and swaps it in with File.Replace,
        // which keeps the hosts file's permissions. A read-only hosts file
        // stays read-only.
        private static string WriteHosts(byte[] data, bool exists)
        {
            string tmp = hostsPath + ".inputtoggle-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, data);
            }
            catch (Exception ex)
            {
                TryDelete(tmp);
                return "hosts-write-failed-" + ex.GetType().Name;
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (!exists)
                    {
                        File.Move(tmp, hostsPath);
                        return null;
                    }
                    FileAttributes a = File.GetAttributes(hostsPath);
                    bool readOnly = (a & FileAttributes.ReadOnly) != 0;
                    if (readOnly) File.SetAttributes(hostsPath, a & ~FileAttributes.ReadOnly);
                    try
                    {
                        File.Replace(tmp, hostsPath, null, true);
                    }
                    finally
                    {
                        if (readOnly)
                        {
                            try { File.SetAttributes(hostsPath, File.GetAttributes(hostsPath) | FileAttributes.ReadOnly); }
                            catch { }
                        }
                    }
                    return null;
                }
                catch (IOException ex)
                {
                    if (attempt >= IO_RETRIES)
                    {
                        TryDelete(tmp);
                        return "hosts-in-use-" + ex.GetType().Name;
                    }
                    Thread.Sleep(IO_RETRY_MS);
                }
                catch (Exception ex)
                {
                    TryDelete(tmp);
                    return "hosts-write-failed-" + ex.GetType().Name;
                }
            }
        }

        private static void FlushDns()
        {
            if (testMode) return;
            try
            {
                if (!DnsFlushResolverCache()) Helper.Log("WARN the DNS cache could not be flushed");
            }
            catch (Exception ex)
            {
                Helper.Log("WARN DNS cache flush: " + ex.GetType().Name);
            }
        }

        // ---- small file helpers ------------------------------------------------
        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        // For the helper's own files (admin-only folders): new file + replace.
        private static void WriteAtomic(string path, byte[] data)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                File.WriteAllBytes(tmp, data);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(tmp, path, null, true);
                    else File.Move(tmp, path);
                    return;
                }
                catch (IOException)
                {
                    // a reader (the tray app) can hold the file for a moment
                    if (attempt >= IO_RETRIES) { TryDelete(tmp); throw; }
                    Thread.Sleep(IO_RETRY_MS);
                }
            }
        }

        private static bool EnsureStateDir()
        {
            if (Directory.Exists(stateDir)) return true;
            string parent = Path.GetDirectoryName(stateDir);
            if (String.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return false;
            Directory.CreateDirectory(stateDir);
            return true;
        }

        // private\ : Administrators and SYSTEM only, nothing inherited.
        private static void EnsurePrivateDir()
        {
            if (!Directory.Exists(privateDir)) Directory.CreateDirectory(privateDir);
            if (testMode) return;
            DirectorySecurity ds = new DirectorySecurity();
            ds.SetAccessRuleProtection(true, false);
            InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            ds.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            ds.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(privateDir, ds);
        }

        private static Dictionary<string, string> ReadKeyValues(string path)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            if (!File.Exists(path)) return d;
            foreach (string raw in File.ReadAllLines(path, Utf8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return d;
        }

        private static string Get(Dictionary<string, string> d, string k)
        {
            string v;
            return d.TryGetValue(k, out v) ? v : null;
        }

        // ---- the PIN -------------------------------------------------------------
        private static string ToHex(byte[] b)
        {
            StringBuilder sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static byte[] FromHex(string s)
        {
            if (s == null || s.Length == 0 || s.Length % 2 != 0) return null;
            byte[] b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++)
            {
                int v;
                if (!int.TryParse(s.Substring(2 * i, 2), NumberStyles.AllowHexSpecifier,
                                  CultureInfo.InvariantCulture, out v)) return null;
                b[i] = (byte)v;
            }
            return b;
        }

        private static byte[] Derive(string pin, byte[] salt, int iterations)
        {
            using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(pin, salt, iterations))
                return kdf.GetBytes(PIN_HASH_BYTES);
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        // A pin.txt that exists but cannot be used (damaged, or edited by
        // hand) still counts as a PIN: nothing can be changed until an
        // administrator deletes the private folder (the forgotten-PIN steps).
        private static PinState LoadPin()
        {
            PinState p = new PinState();
            string path = Path.Combine(privateDir, "pin.txt");
            if (!File.Exists(path)) return p;
            p.Set = true;
            Dictionary<string, string> d;
            try
            {
                d = ReadKeyValues(path);
            }
            catch (Exception)
            {
                p.Damaged = true;
                return p;
            }
            long iter = 0, fails = 0, failTime = 0;
            p.Salt = FromHex(Get(d, "salt"));
            p.Hash = FromHex(Get(d, "hash"));
            bool ok = TryLong(Get(d, "iter"), out iter) && iter >= 1000 && iter <= 10000000
                && TryLong(Get(d, "fails"), out fails) && fails >= 0 && fails < 1000000
                && TryLong(Get(d, "fail_time"), out failTime) && failTime >= 0
                && p.Salt != null && p.Salt.Length >= 8
                && p.Hash != null && p.Hash.Length == PIN_HASH_BYTES;
            if (!ok)
            {
                p.Damaged = true;
                return p;
            }
            p.Iterations = (int)iter;
            p.Fails = (int)fails;
            p.FailTime = failTime;
            return p;
        }

        private static void SavePin(PinState p)
        {
            EnsurePrivateDir();
            StringBuilder sb = new StringBuilder();
            sb.Append("v=1\r\n");
            sb.Append("iter=").Append(L(p.Iterations)).Append("\r\n");
            sb.Append("salt=").Append(ToHex(p.Salt)).Append("\r\n");
            sb.Append("hash=").Append(ToHex(p.Hash)).Append("\r\n");
            sb.Append("fails=").Append(L(p.Fails)).Append("\r\n");
            sb.Append("fail_time=").Append(L(p.FailTime)).Append("\r\n");
            WriteAtomic(Path.Combine(privateDir, "pin.txt"), Utf8.GetBytes(sb.ToString()));
        }

        private static void SetNewPin(string pin)
        {
            PinState p = new PinState();
            p.Salt = new byte[PIN_SALT_BYTES];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
                rng.GetBytes(p.Salt);
            p.Iterations = PIN_ITERATIONS;
            p.Hash = Derive(pin, p.Salt, p.Iterations);
            p.Set = true;
            SavePin(p);
        }

        // result: ok | no-pin | pin-damaged | locked | wrong-pin | invalid. A wrong PIN is
        // counted before the answer is given; after 5 in a row only one guess
        // per 15 minutes is accepted until the right PIN resets the count.
        private static bool CheckPin(PinState p, string pin, out string result, out long lockedUntil,
                                     out int triesLeft)
        {
            lockedUntil = 0;
            triesLeft = -1;
            if (!p.Set) { result = "no-pin"; return false; }
            if (p.Damaged) { result = "pin-damaged"; return false; }
            long now = Now();
            if (p.Fails >= MAX_WRONG_PINS && now < p.FailTime + LOCK_SECONDS)
            {
                result = "locked";
                lockedUntil = p.FailTime + LOCK_SECONDS;
                return false;
            }
            if (!ValidPin(pin)) { result = "invalid"; return false; }
            if (SameBytes(Derive(pin, p.Salt, p.Iterations), p.Hash))
            {
                if (p.Fails != 0)
                {
                    p.Fails = 0;
                    p.FailTime = 0;
                    SavePin(p);
                }
                result = "ok";
                return true;
            }
            p.Fails++;
            p.FailTime = now;
            SavePin(p);
            result = "wrong-pin";
            triesLeft = Math.Max(0, MAX_WRONG_PINS - p.Fails);
            if (p.Fails >= MAX_WRONG_PINS) lockedUntil = now + LOCK_SECONDS;
            return false;
        }

        // ---- the lock (the SYSTEM task and a request can run at once) -------------
        // An open handle on private\lock, shared with nobody. Only
        // administrators and SYSTEM can open a file there, so no other user
        // can hold or block it (any user could create a named mutex first).
        // Windows closes the handle if the helper dies.
        private static FileStream AcquireLock()
        {
            try
            {
                if (!EnsureStateDir()) return null;
                EnsurePrivateDir();
                string path = Path.Combine(privateDir, "lock");
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    try
                    {
                        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                                              FileShare.None);
                    }
                    catch (IOException)
                    {
                        if (sw.ElapsedMilliseconds >= LOCK_WAIT_MS)
                        {
                            Helper.Log("WARN the site-blocking lock stayed busy for 30 s; going on without it");
                            return null;
                        }
                        Thread.Sleep(LOCK_POLL_MS);
                    }
                }
            }
            catch (Exception ex)
            {
                Helper.Log("WARN no site-blocking lock (" + ex.GetType().Name + "); going on without it");
                return null;
            }
        }

        private static void ReleaseLock(FileStream lockFile)
        {
            if (lockFile == null) return;
            try { lockFile.Close(); } catch { }
        }

        // ---- applying the settings ---------------------------------------------
        private static int EnforceLocked(Config c, out string summary)
        {
            long unix = Now();
            DateTime local = DateTime.Now;
            string reason;
            bool wanted = Wanted(c, local, unix, out reason);
            List<string> problems = new List<string>();
            int sites = 0;
            List<string> names = c.Mode == "off" ? new List<string>() : HostNames(c, problems, out sites);
            bool blocking = wanted && names.Count > 0;
            if (wanted && names.Count == 0) reason = "no-sites";
            bool changed;
            string herr = ApplyHosts(blocking ? names : new List<string>(), out changed);
            if (changed)
            {
                FlushDns();
                Helper.Log("SITEBLOCK hosts file now " + (blocking
                    ? "blocks " + L(sites) + " site(s), " + L(names.Count) + " host name(s)"
                    : "blocks nothing") + " (" + reason + ")"
                    + (problems.Count > 0 ? " problems: " + String.Join(",", problems.ToArray()) : ""));
            }
            if (herr != null) Helper.Log("ERROR SITEBLOCK hosts file: " + herr);
            long until = NextChange(c, local, unix);
            try
            {
                WriteStatus(c, blocking, reason, until, sites, herr, problems);
            }
            catch (Exception ex)
            {
                Helper.Log("WARN status.txt not written: " + ex.GetType().Name);
            }
            summary = "SITEBLOCK blocking=" + (blocking ? "1" : "0") + " reason=" + reason
                + " sites=" + L(sites) + " names=" + L(blocking ? names.Count : 0)
                + " changed=" + (changed ? "1" : "0") + " hosts=" + (herr ?? "ok");
            return herr == null ? Helper.EXIT_OK : Helper.EXIT_DEVICE_FAILED;
        }

        // status.txt is rewritten only when something in it changes.
        private static void WriteStatus(Config c, bool blocking, string reason, long until, int sites,
                                        string hostsError, List<string> problems)
        {
            if (!EnsureStateDir()) return;
            StringBuilder sb = new StringBuilder();
            sb.Append("v=1\r\n");
            sb.Append("mode=").Append(c.Mode).Append("\r\n");
            sb.Append("blocking=").Append(blocking ? "1" : "0").Append("\r\n");
            sb.Append("reason=").Append(reason).Append("\r\n");
            sb.Append("until=").Append(L(until)).Append("\r\n");
            sb.Append("allow_until=").Append(L(c.AllowUntil)).Append("\r\n");
            sb.Append("sites=").Append(L(sites)).Append("\r\n");
            sb.Append("hosts=").Append(hostsError ?? "ok").Append("\r\n");
            sb.Append("pin=").Append(LoadPin().Set ? "set" : "unset").Append("\r\n");
            sb.Append("problems=").Append(String.Join(",", problems.ToArray())).Append("\r\n");
            string body = sb.ToString();
            string path = Path.Combine(stateDir, "status.txt");
            if (File.Exists(path))
            {
                string old = File.ReadAllText(path, Utf8);
                int cut = old.IndexOf("updated=", StringComparison.Ordinal);
                if (cut >= 0)
                {
                    int eol = old.IndexOf('\n', cut);
                    old = old.Substring(0, cut) + (eol < 0 ? "" : old.Substring(eol + 1));
                }
                if (old == body) return;
            }
            WriteAtomic(path, Utf8.GetBytes(body + "updated=" + L(Now()) + "\r\n"));
        }

        // --siteblock-enforce (the SiteBlock task, as SYSTEM, every 5 minutes
        // and at startup)
        internal static int EnforceCommand(out string summary)
        {
            FileStream m = AcquireLock();
            try
            {
                return EnforceLocked(LoadConfig(), out summary);
            }
            finally
            {
                ReleaseLock(m);
            }
        }

        // --siteblock-uninstall (the uninstaller, elevated)
        // The settings and PIN are deleted only once the hosts file is clean,
        // so a failed clean-up can be run again.
        internal static int UninstallCommand(out string summary)
        {
            bool changed;
            string herr;
            FileStream m = AcquireLock();
            try
            {
                herr = ApplyHosts(new List<string>(), out changed);
                if (changed) FlushDns();
            }
            finally
            {
                ReleaseLock(m);
            }
            string derr = null;
            if (herr != null) derr = "kept";
            else
            {
                try
                {
                    if (Directory.Exists(stateDir)) Directory.Delete(stateDir, true);
                }
                catch (Exception ex)
                {
                    derr = ex.GetType().Name;
                }
            }
            Helper.Log("SITEBLOCK uninstall: hosts file " + (herr ?? (changed ? "entries removed" : "had no entries"))
                + ", settings folder " + (derr == null ? "removed" : "not removed (" + derr + ")"));
            summary = "SITEBLOCK uninstall hosts=" + (herr ?? "ok") + " changed=" + (changed ? "1" : "0")
                + " folder=" + (derr == null ? "removed" : derr);
            return herr == null ? Helper.EXIT_OK : Helper.EXIT_DEVICE_FAILED;
        }

        private static bool FieldAllowed(string action, string k)
        {
            if (k == "id") return true;
            if (action == "siteblock-pin") return k == "pin" || k == "new_pin";
            if (action == "siteblock-config")
                return k == "pin" || k == "mode" || k == "list" || k == "site" || Array.IndexOf(DAYS, k) >= 0;
            if (action == "siteblock-allow") return k == "pin" || k == "minutes";
            return false;                                      // siteblock-resume: id only
        }

        // A request from the tray app (through \InputToggle\Apply).
        internal static int RequestCommand(string action, List<KeyValuePair<string, string>> fields,
                                           out string summary)
        {
            string id = null, pin = null, newPin = null, minutes = null;
            Config incoming = new Config();
            bool sawMode = false;
            string bad = null;
            Dictionary<string, bool> once = new Dictionary<string, bool>();
            foreach (KeyValuePair<string, string> f in fields)
            {
                string k = f.Key;
                string v = f.Value;
                if (!FieldAllowed(action, k)) { bad = "key-not-allowed-" + k; break; }
                if (k != "site" && k != "list")
                {
                    if (once.ContainsKey(k)) { bad = "duplicate-" + k; break; }
                    once[k] = true;
                }
                if (k == "id") id = v;
                else if (k == "pin") pin = v;
                else if (k == "new_pin") newPin = v;
                else if (k == "minutes") minutes = v;
                else
                {
                    if (k == "mode") sawMode = true;
                    string e = SetConfigKey(incoming, k, v);
                    if (e != null) { bad = e; break; }
                }
            }
            if (!ValidId(id))
            {
                Helper.Log("ERROR SITEBLOCK " + action + " without a valid id");
                summary = "ERROR bad-id";
                return Helper.EXIT_BAD_REQUEST;
            }
            if (bad == null && action == "siteblock-config" && !sawMode) bad = "missing-mode";
            if (bad == null && action == "siteblock-pin" && !ValidPin(newPin)) bad = "bad-new-pin";
            long allowMinutes = 0;
            if (bad == null && action == "siteblock-allow" &&
                (!TryLong(minutes, out allowMinutes) || allowMinutes < 1 || allowMinutes > MAX_ALLOW_MINUTES))
                bad = "bad-minutes";

            FileStream m = AcquireLock();
            try
            {
                if (!EnsureStateDir())
                    return Finish(action, id, "error", "no-settings-folder", 0, -1, Helper.EXIT_FATAL, out summary);
                Dictionary<string, string> last = ReadKeyValues(Path.Combine(stateDir, "result.txt"));
                if (bad == null && Get(last, "id") == id) bad = "replayed-request";
                if (bad != null)
                    return Finish(action, id, "invalid", bad, 0, -1, Helper.EXIT_BAD_REQUEST, out summary);

                PinState p = LoadPin();
                string check = "ok";
                long lockedUntil = 0;
                int triesLeft = -1;
                bool pinNeeded = action != "siteblock-resume" && !(action == "siteblock-pin" && !p.Set);
                if (pinNeeded && pin == null && p.Set)
                    return Finish(action, id, "invalid",
                                  action == "siteblock-pin" ? "pin-already-set" : "missing-pin",
                                  0, -1, Helper.EXIT_BAD_REQUEST, out summary);
                if (pinNeeded && !CheckPin(p, pin, out check, out lockedUntil, out triesLeft))
                    return Finish(action, id, check, "", lockedUntil, triesLeft, Helper.EXIT_BAD_REQUEST, out summary);

                Config c = LoadConfig();
                string detail = "";
                if (action == "siteblock-pin")
                {
                    SetNewPin(newPin);
                    detail = p.Set ? "pin-changed" : "pin-set";
                }
                else if (action == "siteblock-config")
                {
                    incoming.AllowUntil = c.AllowUntil;
                    c = incoming;
                    SaveConfig(c);
                    detail = "saved";
                }
                else if (action == "siteblock-allow")
                {
                    long until = Now() + allowMinutes * 60;
                    c.AllowUntil = (until + 59) / 60 * 60;          // on a minute boundary
                    SaveConfig(c);
                    detail = "allowed-until-" + L(c.AllowUntil);
                }
                else
                {
                    if (c.AllowUntil != 0)
                    {
                        c.AllowUntil = 0;
                        SaveConfig(c);
                    }
                    detail = "resumed";
                }
                string enforced;
                int rc = EnforceLocked(c, out enforced);
                if (rc != Helper.EXIT_OK)
                    return Finish(action, id, "hosts-error", detail, 0, -1, rc, out summary);
                return Finish(action, id, "ok", detail, 0, -1, Helper.EXIT_OK, out summary);
            }
            finally
            {
                ReleaseLock(m);
            }
        }

        private static int Finish(string action, string id, string result, string detail, long lockedUntil,
                                  int triesLeft, int rc, out string summary)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("id=").Append(id).Append("\r\n");
            sb.Append("action=").Append(action).Append("\r\n");
            sb.Append("result=").Append(result).Append("\r\n");
            sb.Append("detail=").Append(detail).Append("\r\n");
            sb.Append("locked_until=").Append(L(lockedUntil)).Append("\r\n");
            sb.Append("tries_left=").Append(triesLeft.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("time=").Append(L(Now())).Append("\r\n");
            try
            {
                WriteAtomic(Path.Combine(stateDir, "result.txt"), Utf8.GetBytes(sb.ToString()));
            }
            catch (Exception ex)
            {
                Helper.Log("WARN result.txt not written: " + ex.GetType().Name);
            }
            Helper.Log("SITEBLOCK " + action + " -> " + result + (detail.Length > 0 ? " (" + detail + ")" : ""));
            summary = "SITEBLOCK " + action + " result=" + result + (detail.Length > 0 ? " detail=" + detail : "");
            return rc;
        }
    }
}
