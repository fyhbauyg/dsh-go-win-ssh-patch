using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using System.Security.Principal;

namespace DshGoWinSshPatch
{
    internal static class Program
    {
        private const string Version = "1.0.2";
        private const string PatchDirName = "win-ssh-patch";
        private const string OpenSshKey = @"SOFTWARE\OpenSSH";

        // ---------------------------------------------------------------
        // 路径
        // ---------------------------------------------------------------
        private static string HomeDir
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
        }

        private static string WorkDir
        {
            get { return Path.Combine(Path.Combine(HomeDir, ".dsh"), PatchDirName); }
        }

        private static string ShimLog
        {
            get { return Path.Combine(WorkDir, "shim.log"); }
        }

        private static string BackupFile
        {
            get { return Path.Combine(WorkDir, "registry-backup.txt"); }
        }

        private static string VersionFile
        {
            get { return Path.Combine(WorkDir, "version.txt"); }
        }

        private static string RunnerPath
        {
            get { return Path.Combine(WorkDir, "dsh-runner.cmd"); }
        }

        private static string PosixEntryPath
        {
            get { return Path.Combine(Path.Combine(HomeDir, "bin"), "dsh"); }
        }

        private static string InstalledExePath
        {
            get { return Path.Combine(WorkDir, "DshGoWinSshPatch.exe"); }
        }

        private static string SelfPath
        {
            get { return Process.GetCurrentProcess().MainModule.FileName; }
        }

        // ---------------------------------------------------------------
        // 入口
        // ---------------------------------------------------------------
        private static int Main(string[] args)
        {
            // sshd 以 "<this exe> -c \"<script>\"" 调用 → shim 模式
            if (args.Length >= 2 && (args[0] == "-c" || args[0] == "-lc"))
            {
                return ShimMode(args[1]);
            }

            string cmd = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";
            switch (cmd)
            {
                case "":
                    // 交互式 SSH 登录时 sshd 不带 -c，必须给用户一个真 shell；
                    // 只有本机双击才进菜单。
                    if (IsSshSession()) return ExecInteractiveShell();
                    return Interactive();
                case "install":
                    return CmdInstall(args);
                case "uninstall":
                    return CmdUninstall();
                case "verify":
                    return CmdVerify();
                case "doctor":
                    return CmdDoctor();
                case "help":
                case "-h":
                case "--help":
                    PrintHelp();
                    return 0;
                default:
                    Console.WriteLine("未知参数: " + args[0]);
                    PrintHelp();
                    return 2;
            }
        }

        // ---------------------------------------------------------------
        // shim 模式
        //   把脚本落成临时文件再交给 bash 读取执行。
        //   绝不能把脚本拼进命令行——MSYS 解析 Windows 命令行时会吞掉反斜杠。
        // ---------------------------------------------------------------
        private static int ShimMode(string script)
        {
            if (script == null) script = "";

            // Windows 适配（v1.0.2）：
            // DSH Go 用 Git bash 的 $HOME 展开 "~/..."，得到 POSIX 路径 /c/Users/...
            // dsh（Windows 进程）把它解析成 C:\c\Users\...，会话落到另一个工作区。
            // 在交给 bash 之前把 $HOME 改写成 Windows 形式，使 App 拿到的 home
            // 与后续创建的会话 cwd 都正确。
            if (script.IndexOf("DSHAPP home", StringComparison.Ordinal) >= 0)
            {
                string winHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
                script = script.Replace("${HOME}", winHome).Replace("$HOME", winHome);
            }

            string bash = FindBash();
            if (bash == null)
            {
                WriteShimLog("FATAL: bash not found");
                Console.Error.WriteLine("dsh-go-win-ssh-patch: Git bash (bash.exe) not found. Run 'DshGoWinSshPatch.exe doctor'.");
                return 127;
            }

            string tmp = Path.Combine(Path.GetTempPath(), "dshshim-" + Guid.NewGuid().ToString("N") + ".sh");
            try
            {
                File.WriteAllText(tmp, script, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                WriteShimLog("FATAL: tmpwrite " + ex.Message);
                Console.Error.WriteLine(ex.Message);
                return 125;
            }

            WriteShimLog(string.Format("{0} len={1} cr={2} lf={3}",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                script.Length,
                script.IndexOf('\r') >= 0 ? "yes" : "no",
                script.IndexOf('\n') >= 0 ? "yes" : "no"));

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = bash;
                psi.Arguments = "\"" + tmp.Replace('\\', '/') + "\"";
                psi.UseShellExecute = false;
                Process p = Process.Start(psi);
                p.WaitForExit();
                WriteShimLog("EXIT=" + p.ExitCode);
                return p.ExitCode;
            }
            catch (Exception ex)
            {
                WriteShimLog("FATAL: spawn " + ex.Message);
                Console.Error.WriteLine(ex.Message);
                return 125;
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }

        // ---------------------------------------------------------------
        // 交互式 shell 透传
        // ---------------------------------------------------------------
        private static bool IsSshSession()
        {
            return Environment.GetEnvironmentVariable("SSH_CONNECTION") != null
                || Environment.GetEnvironmentVariable("SSH_CLIENT") != null;
        }

        private static int ExecInteractiveShell()
        {
            string bash = FindBash();
            if (bash == null)
            {
                Console.Error.WriteLine("dsh-go-win-ssh-patch: Git bash not found; cannot start an interactive shell.");
                return 127;
            }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = bash;
                psi.Arguments = "-i";
                psi.UseShellExecute = false;
                Process p = Process.Start(psi);
                p.WaitForExit();
                return p.ExitCode;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 125;
            }
        }

        // ---------------------------------------------------------------
        // install
        // ---------------------------------------------------------------
        private static int CmdInstall(string[] args)
        {
            string explicitDsh = null;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--dsh" && i + 1 < args.Length) explicitDsh = args[i + 1];
            }

            if (!IsElevated())
            {
                return RelaunchElevated(explicitDsh == null
                    ? "install"
                    : "install --dsh \"" + explicitDsh + "\"");
            }

            string bash = FindBash();
            if (bash == null)
            {
                Console.WriteLine("[x] 未找到 Git for Windows 的 bash.exe");
                Console.WriteLine("    请先安装 Git for Windows: https://git-scm.com/download/win");
                return 3;
            }
            Console.WriteLine("[+] bash : " + bash);

            string dshCmd = explicitDsh != null ? explicitDsh : FindDshCmd();
            if (dshCmd == null)
            {
                Console.WriteLine("[x] 未找到 dsh.cmd（DSH 桌面端或 npm 全局安装的 dsh）");
                Console.WriteLine("    桌面端: https://www.deepseek.com/harness/");
                Console.WriteLine("    或用 --dsh \"<dsh.cmd 绝对路径>\" 指定");
                return 4;
            }
            Console.WriteLine("[+] dsh  : " + dshCmd);

            Directory.CreateDirectory(WorkDir);
            Directory.CreateDirectory(Path.GetDirectoryName(PosixEntryPath));

            // 把自身复制到稳定位置：注册表必须指向不会被随手删掉的路径，
            // 而不是 Downloads 或临时工作目录。
            string installedExe = InstalledExePath;
            if (!string.Equals(SafeFullPath(SelfPath), SafeFullPath(installedExe), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(installedExe)) File.Delete(installedExe);
                    File.Copy(SelfPath, installedExe, true);
                    Console.WriteLine("[+] 已就位 " + installedExe);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[x] 复制到稳定位置失败: " + ex.Message);
                    Console.WriteLine("    请把 exe 放到一个固定目录后重试，或手动复制到该路径。");
                    return 6;
                }
            }
            else
            {
                Console.WriteLine("[+] 已就位 " + installedExe);
            }

            WriteRunner(dshCmd);
            Console.WriteLine("[+] 已写入 " + RunnerPath);

            File.WriteAllText(VersionFile, Version, new UTF8Encoding(false));
            Console.WriteLine("[+] 版本标记 " + Version);

            WritePosixEntry();
            Console.WriteLine("[+] 已写入 " + PosixEntryPath);

            BackupCurrentRegistry();
            ApplyRegistry(installedExe);
            Console.WriteLine("[+] 已配置 HKLM\\" + OpenSshKey);

            RestartSshd();

            Console.WriteLine();
            Console.WriteLine("安装完成。手机端「编辑主机」按以下填写：");
            Console.WriteLine("  实例管理 : 托管启动");
            Console.WriteLine("  启动命令 : dsh web");
            Console.WriteLine("  工作目录 : ~/Documents/dsh    (POSIX 写法，%USERPROFILE% 在这里不生效)");
            Console.WriteLine();
            Console.WriteLine("自检 : DshGoWinSshPatch.exe verify");
            Console.WriteLine("卸载 : DshGoWinSshPatch.exe uninstall");
            return 0;
        }

        private static int CmdUninstall()
        {
            if (!IsElevated())
            {
                return RelaunchElevated("uninstall");
            }

            RestoreRegistry();
            RestartSshd();

            TryDelete(PosixEntryPath);
            TryDelete(RunnerPath);
            TryDelete(VersionFile);
            TryDelete(ShimLog);
            TryDelete(BackupFile);

            Console.WriteLine("[+] 已恢复 OpenSSH 默认 shell 设置并清理入口文件。");
            Console.WriteLine("    注册表备份缺失时会直接删除相关值，效果等同系统默认 cmd.exe。");
            Console.WriteLine();
            Console.WriteLine("    目录 " + WorkDir + " 内只剩正在运行的 exe 副本（无法自删），");
            Console.WriteLine("    可重启后手动删除，留着也无害。");
            return 0;
        }

        private static int CmdVerify()
        {
            string installedExe = InstalledExePath;
            string cur = ReadRegString("DefaultShell");
            string opt = ReadRegString("DefaultShellCommandOption");
            object dwe = ReadRegDword("DefaultShellEscapeArguments");

            Console.WriteLine("DefaultShell                = " + (cur == null ? "(未设置，系统默认 cmd.exe)" : cur));
            Console.WriteLine("DefaultShellCommandOption   = " + (opt == null ? "(未设置)" : opt));
            Console.WriteLine("DefaultShellEscapeArguments = " + (dwe == null ? "(未设置)" : dwe.ToString()));

            bool self = cur != null && string.Equals(SafeFullPath(cur), SafeFullPath(installedExe), StringComparison.OrdinalIgnoreCase);
            bool registeredExists = cur != null && File.Exists(cur);
            Console.WriteLine("指向已安装副本              = " + (self ? "是" : "否"));
            Console.WriteLine("注册表目标文件存在          = " + (cur == null ? "n/a" : (registeredExists ? "是" : "否")));

            string installedVer = File.Exists(VersionFile) ? File.ReadAllText(VersionFile).Trim() : "(无)";
            Console.WriteLine("版本                        = 本程序 " + Version + " / 已安装 " + installedVer);
            bool verMatch = string.Equals(installedVer, Version, StringComparison.OrdinalIgnoreCase);

            Console.WriteLine();
            Console.WriteLine("--- 链路自检 ---");
            // 用 sshd 真正会调用的那个 exe 做自检
            string probeExe = registeredExists ? cur : SelfPath;
            string script = "sh -lc 'command -v dsh; dsh --version'";
            Console.WriteLine("执行: \"" + probeExe + "\" -c \"" + script + "\"");

            int rc;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = probeExe;
                psi.Arguments = "-c \"" + script.Replace("\"", "\\\"") + "\"";
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = Process.Start(psi);
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();
                rc = p.ExitCode;
                if (stdout.Trim().Length > 0) Console.WriteLine(stdout.TrimEnd());
                if (stderr.Trim().Length > 0) Console.WriteLine(stderr.TrimEnd());
            }
            catch (Exception ex)
            {
                Console.WriteLine("启动失败: " + ex.Message);
                rc = 125;
            }

            Console.WriteLine("退出码 = " + rc);
            Console.WriteLine();

            if (!verMatch)
            {
                Console.WriteLine("[!] 已安装版本与本程序不一致，建议重新运行 install 覆盖安装。");
            }

            if (rc == 0 && self && registeredExists)
            {
                Console.WriteLine("结果: PASS" + (verMatch ? "" : "（版本不一致）"));
                return 0;
            }
            Console.WriteLine("结果: FAIL （Git bash / dsh 是否可用，运行 doctor 查看）");
            return 1;
        }

        private static int CmdDoctor()
        {
            Console.WriteLine("DshGoWinSshPatch " + Version);
            Console.WriteLine("本程序 : " + SelfPath);
            Console.WriteLine("管理员 : " + (IsElevated() ? "是" : "否"));
            Console.WriteLine("用户   : " + HomeDir);
            Console.WriteLine("bash   : " + (FindBash() == null ? "(未找到)" : FindBash()));
            Console.WriteLine("dsh    : " + (FindDshCmd() == null ? "(未找到)" : FindDshCmd()));
            Console.WriteLine("工作区 : " + WorkDir + (Directory.Exists(WorkDir) ? "" : "  (不存在)"));
            Console.WriteLine("入口   : " + PosixEntryPath + (File.Exists(PosixEntryPath) ? "" : "  (不存在)"));
            Console.WriteLine("注册表 : " + (ReadRegString("DefaultShell") == null ? "(未设置)" : ReadRegString("DefaultShell")));
            Console.WriteLine("SSH会话: " + (IsSshSession() ? "是" : "否"));
            Console.WriteLine("版本   : 本程序 " + Version + " / 已安装 " + (File.Exists(VersionFile) ? File.ReadAllText(VersionFile).Trim() : "(无)"));
            Console.WriteLine("sshd   : " + SshdStatus());
            Console.WriteLine("日志   : " + (File.Exists(ShimLog) ? ShimLog + " (" + new FileInfo(ShimLog).Length + " 字节)" : "(无)"));
            return 0;
        }

        private static string SshdStatus()
        {
            try
            {
                System.ServiceProcess.ServiceController sc = new System.ServiceProcess.ServiceController("sshd");
                return sc.Status.ToString();
            }
            catch (Exception ex)
            {
                return "读取失败: " + ex.Message;
            }
        }

        // ---------------------------------------------------------------
        // 文件生成
        // ---------------------------------------------------------------
        private static void WriteRunner(string dshCmd)
        {
            // 不在写死路径上赌命：install 时找到的路径作为首选，
            // 失效时按常见安装位置探测，最后才报错。
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal");
            sb.AppendLine("rem generated by dsh-go-win-ssh-patch " + Version);
            sb.AppendLine("set \"DSH=" + (dshCmd == null ? "" : dshCmd) + "\"");
            sb.AppendLine("if defined DSH if exist \"%DSH%\" goto run");
            sb.AppendLine("set \"DSH=%LOCALAPPDATA%\\Programs\\DeepSeek Harness\\resources\\runtime\\cli\\bin\\dsh.cmd\"");
            sb.AppendLine("if exist \"%DSH%\" goto run");
            sb.AppendLine("set \"DSH=%ProgramFiles%\\DeepSeek Harness\\resources\\runtime\\cli\\bin\\dsh.cmd\"");
            sb.AppendLine("if exist \"%DSH%\" goto run");
            sb.AppendLine("set \"DSH=%APPDATA%\\npm\\dsh.cmd\"");
            sb.AppendLine("if exist \"%DSH%\" goto run");
            sb.AppendLine("echo dsh-go-win-ssh-patch: cannot find dsh.cmd 1>&2");
            sb.AppendLine("echo Fix: DshGoWinSshPatch.exe install --dsh \"^<dsh.cmd absolute path^>\" 1>&2");
            sb.AppendLine("exit /b 127");
            sb.AppendLine(":run");
            sb.AppendLine("call \"%DSH%\" %*");
            sb.AppendLine("exit /b %errorlevel%");
            File.WriteAllText(RunnerPath, sb.ToString(), new ASCIIEncoding());
        }

        private static void WritePosixEntry()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("#!/bin/sh\n");
            sb.Append("# generated by dsh-go-win-ssh-patch " + Version + "\n");
            sb.Append("# POSIX-side dsh entry: hand over to the DSH desktop CLI\n");
            sb.Append("exec cmd //c \"" + RunnerPath + "\" \"$@\"\n");
            File.WriteAllText(PosixEntryPath, sb.ToString(), new UTF8Encoding(false));
        }

        // ---------------------------------------------------------------
        // 注册表
        // ---------------------------------------------------------------
        private static void BackupCurrentRegistry()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("DefaultShell=" + (ReadRegString("DefaultShell") == null ? "" : ReadRegString("DefaultShell")));
            sb.AppendLine("DefaultShellCommandOption=" + (ReadRegString("DefaultShellCommandOption") == null ? "" : ReadRegString("DefaultShellCommandOption")));
            object dwe = ReadRegDword("DefaultShellEscapeArguments");
            sb.AppendLine("DefaultShellEscapeArguments=" + (dwe == null ? "" : dwe.ToString()));
            File.WriteAllText(BackupFile, sb.ToString(), new UTF8Encoding(false));
        }

        private static void ApplyRegistry(string exePath)
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(OpenSshKey))
            {
                if (k == null) throw new InvalidOperationException("无法打开 HKLM\\" + OpenSshKey);
                k.SetValue("DefaultShell", exePath, RegistryValueKind.String);
                k.SetValue("DefaultShellCommandOption", "-c", RegistryValueKind.String);
                k.SetValue("DefaultShellEscapeArguments", 1, RegistryValueKind.DWord);
            }
        }

        private static void RestoreRegistry()
        {
            if (!File.Exists(BackupFile))
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(OpenSshKey, true))
                {
                    if (k != null)
                    {
                        k.DeleteValue("DefaultShell", false);
                        k.DeleteValue("DefaultShellCommandOption", false);
                        k.DeleteValue("DefaultShellEscapeArguments", false);
                    }
                }
                return;
            }

            Dictionary<string, string> map = new Dictionary<string, string>();
            foreach (string line in File.ReadAllLines(BackupFile))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) map[line.Substring(0, eq)] = line.Substring(eq + 1);
            }

            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(OpenSshKey))
            {
                if (k == null) return;
                SetOrDelete(k, "DefaultShell", GetOrNull(map, "DefaultShell"), RegistryValueKind.String);
                SetOrDelete(k, "DefaultShellCommandOption", GetOrNull(map, "DefaultShellCommandOption"), RegistryValueKind.String);
                string dwe = GetOrNull(map, "DefaultShellEscapeArguments");
                if (dwe == null) k.DeleteValue("DefaultShellEscapeArguments", false);
                else k.SetValue("DefaultShellEscapeArguments", int.Parse(dwe), RegistryValueKind.DWord);
            }
        }

        private static void SetOrDelete(RegistryKey k, string name, string value, RegistryValueKind kind)
        {
            if (value == null) k.DeleteValue(name, false);
            else k.SetValue(name, value, kind);
        }

        private static string GetOrNull(Dictionary<string, string> map, string key)
        {
            string v;
            if (!map.TryGetValue(key, out v)) return null;
            return string.IsNullOrEmpty(v) ? null : v;
        }

        private static string ReadRegString(string name)
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(OpenSshKey))
            {
                if (k == null) return null;
                object v = k.GetValue(name);
                return v == null ? null : v.ToString();
            }
        }

        private static object ReadRegDword(string name)
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(OpenSshKey))
            {
                if (k == null) return null;
                return k.GetValue(name);
            }
        }

        // ---------------------------------------------------------------
        // 环境探测
        // ---------------------------------------------------------------
        private static string FindBash()
        {
            string[] candidates = new string[]
            {
                @"C:\Program Files\Git\bin\bash.exe",
                @"C:\Program Files (x86)\Git\bin\bash.exe",
                @"C:\Program Files\Git\usr\bin\bash.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\Git\bin\bash.exe")
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return FindOnPath("bash.exe");
        }

        private static string FindDshCmd()
        {
            string[] candidates = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\DeepSeek Harness\resources\runtime\cli\bin\dsh.cmd"),
                @"C:\Program Files\DeepSeek Harness\resources\runtime\cli\bin\dsh.cmd",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"npm\dsh.cmd")
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return FindOnPath("dsh.cmd");
        }

        private static string FindOnPath(string fileName)
        {
            string path = Environment.GetEnvironmentVariable("PATH");
            if (path == null) return null;
            foreach (string dir in path.Split(';'))
            {
                if (dir == null || dir.Trim().Length == 0) continue;
                try
                {
                    string full = Path.Combine(dir.Trim(), fileName);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        private static string SafeFullPath(string p)
        {
            try { return Path.GetFullPath(p); }
            catch { return p; }
        }

        private static bool IsElevated()
        {
            try
            {
                WindowsIdentity id = WindowsIdentity.GetCurrent();
                WindowsPrincipal p = new WindowsPrincipal(id);
                return p.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static int RelaunchElevated(string arguments)
        {
            Console.WriteLine("[i] 需要管理员权限，正在请求提升...");
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = SelfPath;
                psi.Arguments = arguments;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process p = Process.Start(psi);
                if (p == null) return 0;
                p.WaitForExit();
                return p.ExitCode;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!] 提升失败: " + ex.Message);
                Console.WriteLine("    请右键以管理员身份重新运行本程序。");
                return 5;
            }
        }

        private static void RestartSshd()
        {
            try
            {
                System.ServiceProcess.ServiceController sc = new System.ServiceProcess.ServiceController("sshd");
                if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Running)
                {
                    sc.Stop();
                    sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                sc.Start();
                sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                Console.WriteLine("[+] sshd 已重启");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!] sshd 重启失败: " + ex.Message);
                Console.WriteLine("    请手动执行: Restart-Service sshd");
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void WriteShimLog(string line)
        {
            try
            {
                Directory.CreateDirectory(WorkDir);
                File.AppendAllText(ShimLog, line + "\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        // ---------------------------------------------------------------
        // 交互菜单
        // ---------------------------------------------------------------
        private static int Interactive()
        {
            Console.WriteLine("DshGoWinSshPatch " + Version);
            Console.WriteLine("修复 DSH Go 在 Windows 远端 SSH「托管启动」失败");
            Console.WriteLine();
            Console.WriteLine("  1) 安装补丁");
            Console.WriteLine("  2) 自检 (verify)");
            Console.WriteLine("  3) 环境诊断 (doctor)");
            Console.WriteLine("  4) 卸载");
            Console.WriteLine("  0) 退出");
            Console.WriteLine();
            Console.Write("请选择: ");
            string input = Console.ReadLine();
            switch ((input == null ? "" : input.Trim()))
            {
                case "1": return CmdInstall(new string[] { "install" });
                case "2": return CmdVerify();
                case "3": return CmdDoctor();
                case "4": return CmdUninstall();
                default: return 0;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("DshGoWinSshPatch " + Version + " — DSH Go + Windows 远端 SSH 托管启动修复");
            Console.WriteLine();
            Console.WriteLine("用法:");
            Console.WriteLine("  DshGoWinSshPatch.exe                 交互式菜单");
            Console.WriteLine("  DshGoWinSshPatch.exe install         安装补丁（自动请求管理员）");
            Console.WriteLine("  DshGoWinSshPatch.exe install --dsh \"<dsh.cmd 路径>\"");
            Console.WriteLine("  DshGoWinSshPatch.exe verify          自检");
            Console.WriteLine("  DshGoWinSshPatch.exe doctor          环境诊断");
            Console.WriteLine("  DshGoWinSshPatch.exe uninstall       卸载（自动请求管理员）");
            Console.WriteLine();
            Console.WriteLine("原理:");
            Console.WriteLine("  把 sshd 的 DefaultShell 指向本程序。App 以 'sh -lc <多行脚本>' 下发命令时，");
            Console.WriteLine("  由本程序把脚本落成临时文件再交给 Git bash 读取执行，");
            Console.WriteLine("  绕开 cmd.exe 的截断与 Windows 命令行的反斜杠解析。");
        }
    }
}
