using System;
using System.IO;
using ClientCore;
using Rampastring.Tools;

namespace DTAClient.DXGUI.Expand;

/// <summary>
/// VideoConfigHelper
/// 从 Resources/Expand/video_config.ini 读取配置，供各界面调用。
/// </summary>
public static class VideoConfigHelper
{
    private static IniFile _ini;
    private static bool _loaded = false;
    private static readonly string configPath = Path.Combine("Resources", "Expand", "video_config.ini");

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;

        try
        {
            if (File.Exists(configPath))
                _ini = new IniFile(configPath);
            else
                Logger.Log($"VideoConfigHelper: 未找到配置文件 {configPath}，将使用默认值。");
        }
        catch (Exception ex)
        {
            Logger.Log($"VideoConfigHelper: 加载配置失败: {ex.Message}");
        }

        _loaded = true;
    }

    public static bool GetBool(string section, string key, bool defaultValue)
    {
        EnsureLoaded();
        return _ini?.GetBooleanValue(section, key, defaultValue) ?? defaultValue;
    }

    public static string GetString(string section, string key, string defaultValue)
    {
        EnsureLoaded();
        return _ini?.GetStringValue(section, key, defaultValue) ?? defaultValue;
    }

    public static int GetInt(string section, string key, int defaultValue)
    {
        EnsureLoaded();
        return _ini?.GetIntValue(section, key, defaultValue) ?? defaultValue;
    }

    /// <summary>
    /// 根据主题路径拼接视频或图片素材目录。
    /// 默认 Resources/{theme}/{folder}，否则 Resources/{folder}
    /// </summary>
    public static string ResolveMediaFolder(string folder)
    {
        try
        {
            string theme = UserINISettings.Instance.ClientTheme;
            string themedPath = Path.Combine("Resources", theme, folder);
            if (Directory.Exists(themedPath))
                return themedPath;

            string fallback = Path.Combine("Resources", folder);
            if (Directory.Exists(fallback))
                return fallback;

            return "Resources"; // 最后保底
        }
        catch
        {
            return "Resources";
        }
    }
}
