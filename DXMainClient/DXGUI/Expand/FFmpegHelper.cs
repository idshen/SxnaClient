using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Rampastring.Tools;

namespace DTAClient.DXGUI.Expand
{
    /// <summary>
    /// FFmpegHelper：用于跨平台检测与返回 ffmpeg 可执行文件路径。
    /// 支持 Windows / macOS，自动处理执行权限。
    /// 若文件不存在或无执行权限，将记录日志并返回 null。
    /// </summary>
    public static class FFmpegHelper
    {
        /// <summary>
        /// 根据平台返回合适的 ffmpeg 可执行文件路径。
        /// 优先级：
        /// 1. Resources 目录下的特定平台版本（推荐）
        /// 2. 环境变量 FFMPEG_PATH
        /// 3. 系统 PATH（系统安装的 ffmpeg）
        /// </summary>
        public static string GetPlatformFFmpegPath()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string ffmpegPath = null;

                // 平台检测
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    ffmpegPath = Path.Combine(baseDir, "Resources","Expand","ffmpeg-win64.exe");
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    ffmpegPath = Path.Combine(baseDir, "Resources","Expand", "ffmpeg-macos");
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    ffmpegPath = Path.Combine(baseDir, "Resources","Expand", "ffmpeg-linux");
                }

                // 1️⃣ 检查 Resources 目录中的文件
                if (!string.IsNullOrEmpty(ffmpegPath) && File.Exists(ffmpegPath))
                {
                    EnsureExecutablePermission(ffmpegPath);
                    Logger.Log($"FFmpegHelper: 使用资源目录中的 ffmpeg: {ffmpegPath}");
                    return ffmpegPath;
                }

                // 2️⃣ 检查环境变量 FFMPEG_PATH
                var envPath = Environment.GetEnvironmentVariable("FFMPEG_PATH");
                if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
                {
                    Logger.Log($"FFmpegHelper: 使用环境变量指定的 ffmpeg: {envPath}");
                    return envPath;
                }

                // 3️⃣ 检查系统 PATH（用户自行安装）
                string name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffmpeg.exe" : "ffmpeg";
                var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var p in pathEnv.Split(Path.PathSeparator))
                {
                    try
                    {
                        var candidate = Path.Combine(p.Trim(), name);
                        if (File.Exists(candidate))
                        {
                            Logger.Log($"FFmpegHelper: 在系统 PATH 中找到 ffmpeg: {candidate}");
                            return candidate;
                        }
                    }
                    catch { }
                }

                // 未找到
                Logger.Log("FFmpegHelper: 未找到 ffmpeg 可执行文件，请确认已包含或安装。");
                return null;
            }
            catch (Exception ex)
            {
                Logger.Log($"FFmpegHelper: 获取 ffmpeg 路径时出错: {ex}");
                return null;
            }
        }

        /// <summary>
        /// 对 macOS 或 Linux 平台的 ffmpeg 文件执行 chmod +x 操作，确保可执行。
        /// </summary>
        private static void EnsureExecutablePermission(string ffmpegPath)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
                    RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    var chmod = new ProcessStartInfo
                    {
                        FileName = "/bin/chmod",
                        Arguments = $"+x \"{ffmpegPath}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var proc = Process.Start(chmod))
                    {
                        proc?.WaitForExit(2000);
                    }
                    Logger.Log($"FFmpegHelper: 已为 {ffmpegPath} 设置可执行权限 (+x)");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"FFmpegHelper: 设置执行权限失败 ({ffmpegPath}): {ex.Message}");
            }
        }
    }
}
