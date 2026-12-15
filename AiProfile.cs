using System;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Puls
{
    internal sealed class AiProfile
    {
        internal static readonly string[] Providers =
            { "OpenRouter", "OpenAI", "DeepSeek", "Ollama", "LM Studio", "Другой" };

        public string Provider = "OpenRouter";
        public string Model = "openrouter/free";
        public string BaseUrl = "https://openrouter.ai/api/v1";
        [NonSerialized, ScriptIgnore, System.Xml.Serialization.XmlIgnore]
        public string SessionKey = "";
        internal string KeyReference = "";
        internal bool RememberKey { get { return !string.IsNullOrEmpty(KeyReference); } }
        internal bool KeyUnavailable
        {
            get { return RememberKey && (!ValidKey(SessionKey) || !CredentialStore.Matches(this)); }
        }

        internal AiProfile Snapshot() { return (AiProfile)MemberwiseClone(); }

        internal static AiProfile Default(string provider)
        {
            switch (provider)
            {
                case "OpenRouter": return new AiProfile();
                case "OpenAI": return new AiProfile { Provider = provider,
                    BaseUrl = "https://api.openai.com/v1", Model = "gpt-5.4-mini" };
                case "DeepSeek": return new AiProfile { Provider = provider,
                    BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-flash" };
                case "Ollama": return new AiProfile { Provider = provider,
                    BaseUrl = "http://127.0.0.1:11434/v1", Model = "" };
                case "LM Studio": return new AiProfile { Provider = provider,
                    BaseUrl = "http://127.0.0.1:1234/v1", Model = "" };
                default: return new AiProfile { Provider = provider, BaseUrl = "", Model = "" };
            }
        }

        internal string KeyName
        {
            get
            {
                switch (Provider)
                {
                    case "OpenRouter": return "OPENROUTER_API_KEY";
                    case "OpenAI": return "OPENAI_API_KEY";
                    case "DeepSeek": return "DEEPSEEK_API_KEY";
                    default: return "";
                }
            }
        }

        internal bool Free
        {
            get
            {
                return Provider == "OpenRouter" && Model != null &&
                    (Model == "openrouter/free" || Model.EndsWith(":free", StringComparison.Ordinal));
            }
        }

        // Check the original spelling too. Uri alone normalizes 127.1, octal,
        // hex and integer addresses to loopback, which must not permit plain HTTP.
        private static bool Address(string value, out bool local)
        {
            local = false;
            if (string.IsNullOrEmpty(value) || value.Length > 1024) return false;
            var match = Regex.Match(value,
                @"\Ahttps?://(?<host>\[[0-9a-f:.]+\]|[a-z0-9.-]+)(?::[0-9]{1,5})?(?:/[a-z0-9._~+/-]*)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            Uri uri;
            if (!match.Success || !Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                uri.Port <= 0 || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query) ||
                !uri.IsWellFormedOriginalString()) return false;
            string host = match.Groups["host"].Value;
            local = host == "127.0.0.1" || host == "[::1]" ||
                host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
            return local || uri.Scheme == Uri.UriSchemeHttps;
        }

        internal bool Local
        {
            get { bool local; return Address(BaseUrl, out local) && local; }
        }

        internal static bool ValidModel(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 256 || LooksSensitive(id) ||
                id.Contains("://") || id.Contains("..")) return false;
            foreach (char c in id)
                if (!char.IsLetterOrDigit(c) && "._-/:+@~".IndexOf(c) < 0) return false;
            return true;
        }

        internal static bool LooksSensitive(string value)
        {
            return Regex.IsMatch(value, @"\bsk-[A-Za-z0-9_-]{16,}", RegexOptions.CultureInvariant);
        }

        internal static bool ValidKey(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 4096) return false;
            foreach (char c in value) if (c < 33 || c > 126) return false;
            return true;
        }

        internal string Validate(bool needModel, bool settingsOnly = false)
        {
            if (Array.IndexOf(Providers, Provider) < 0) return "Выберите сервис ИИ.";
            bool local;
            if (!Address(BaseUrl, out local) || LooksSensitive(BaseUrl))
                return "Укажите адрес API без ключа и параметров. HTTP разрешён только на этом ПК.";
            if (KeyName != "" && BaseUrl.TrimEnd('/') != Default(Provider).BaseUrl)
                return "Для выбранного сервиса требуется его официальный адрес API.";
            if ((Provider == "Ollama" || Provider == "LM Studio") && !local)
                return "Для удалённого сервера выберите «Другой» и укажите HTTPS-адрес.";
            if (needModel && !ValidModel(Model)) return "Выберите модель или введите её идентификатор.";
            if (!settingsOnly && KeyUnavailable)
                return "Сохранённый ключ недоступен. Введите новый ключ или удалите сохранённый.";
            if (!string.IsNullOrEmpty(SessionKey) &&
                (!ValidKey(SessionKey) || BaseUrl.Contains(SessionKey) ||
                (Model != null && Model.Contains(SessionKey)))) return "Проверьте ключ и поля подключения.";
            return null;
        }
    }
}
