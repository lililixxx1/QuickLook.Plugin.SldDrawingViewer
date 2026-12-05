using System;
using System.IO;
using System.Reflection;
using QuickLook.Common.Helpers;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>
    /// 界面文字。英文写在代码里兜底;其他语言读插件目录下的 Translations.config
    /// (QuickLook 自带的翻译机制,按当前界面语言取对应节点)。翻译读不到时一律退回英文,不影响功能。
    /// </summary>
    internal static class Strings
    {
        private static string _translationFile;

        public static string Get(string key, string english)
        {
            try
            {
                if (_translationFile == null)
                {
                    string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                    _translationFile = Path.Combine(dir ?? "", "Translations.config");
                }
                if (!File.Exists(_translationFile))
                    return english;

                string text = TranslationHelper.Get(key, _translationFile, failsafe: english);
                return string.IsNullOrEmpty(text) ? english : text;
            }
            catch (Exception)
            {
                // 翻译只是锦上添花
                return english;
            }
        }

        public static string Format(string key, string english, params object[] args)
        {
            return string.Format(Get(key, english), args);
        }
    }
}
