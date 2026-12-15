using System;
#if MANAGED_TRAY
using System.Diagnostics.Eventing.Reader;
using System.ServiceProcess;
#endif

namespace Puls
{
    internal static class Edition
    {
#if MANAGED_TRAY
        internal static bool Managed { get { return true; } }
        internal const string Profile = "PulsTrayManaged";
#else
        internal static bool Managed { get { return false; } }
        internal const string Profile = "PulsTray";
#endif

        internal static string AgentStatus()
        {
#if MANAGED_TRAY
            try
            {
                using (var service = new ServiceController("PulsTrayAgent"))
                    if (service.Status != ServiceControllerStatus.Running)
                        return "Служба мониторинга остановлена.";
            }
            catch (Exception) { return "Состояние службы недоступно."; }
            const string running = "Служба запущена. ";
            try
            {
                var query = new EventLogQuery("Application", PathType.LogName,
                    "*[System[Provider[@Name='PulsTrayAgent']]]") { ReverseDirection = true };
                using (var reader = new EventLogReader(query))
                using (var last = reader.ReadEvent(TimeSpan.FromSeconds(1)))
                {
                    if (last == null) return running + "Нет записи о передаче.";
                    string text;
                    switch (last.Id)
                    {
                        case 1001: text="передача отключена"; break;
                        case 1002: text="ошибка конфигурации"; break;
                        case 1003: text="сбор данных"; break;
                        case 1004: text="нет подходящего сертификата"; break;
                        case 1005: text="шлюз не подтвердил доставку"; break;
                        case 1006: text="шлюз принял сводку"; break;
                        case 1007: text="шлюз принял предупреждение"; break;
                        case 1008: text="шлюз принял критический сигнал"; break;
                        default: return running + "Ожидается обновление статуса.";
                    }
                    string at = last.TimeCreated.HasValue ? " (" + last.TimeCreated.Value.ToLocalTime().ToString("dd.MM HH:mm") + ")" : "";
                    return running + "Последняя смена статуса" + at + " — " + text + ".";
                }
            }
            catch (Exception) { return running + "Журнал переходов недоступен."; }
#else
            return "";
#endif
        }
    }
}
