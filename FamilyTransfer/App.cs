using System;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace FamilyTransfer
{
    [Autodesk.Revit.Attributes.Transaction(
        Autodesk.Revit.Attributes.TransactionMode.Manual)]
    public class App : IExternalApplication
    {
        public static UIApplication CurrentUIApp { get; set; }

        private static ExternalEvent _exportExternalEvent;
        private static ExportExternalEventHandler _exportHandler;
        private static bool _exportInProgress;

        private static readonly string LogPath =
            Path.Combine(
                Path.GetDirectoryName(
                    typeof(App).Assembly.Location),
                "FamilyTransfer_App.log");

        public Result OnStartup(
            UIControlledApplication application)
        {
            try
            {
                ExportSettings.Load();

                _exportHandler =
                    new ExportExternalEventHandler();

                _exportExternalEvent =
                    ExternalEvent.Create(_exportHandler);

                string assemblyPath =
                    typeof(App).Assembly.Location;

                try
                {
                    application.CreateRibbonTab(
                        "SpecTransfer");
                }
                catch
                {
                    // Вкладка уже существует
                }

                RibbonPanel panel =
                    application.CreateRibbonPanel(
                        "SpecTransfer",
                        "Панелька");

                PushButtonData buttonData =
                    new PushButtonData(
                        "WriteFamSpec",
                        "Выгрузка спеки",
                        assemblyPath,
                        "RevitToMySQL.ExportDuctsToMySQL");

                panel.AddItem(buttonData);

                application.ControlledApplication
                    .DocumentSynchronizedWithCentral
                    += OnDocumentSynchronized;

                Log(
                    "Плагин запущен. " +
                    "Автоматический режим: " +
                    ExportSettings.AutoRunAfterSync);

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Log("Ошибка OnStartup: " + ex);
                return Result.Failed;
            }
        }

        public Result OnShutdown(
            UIControlledApplication application)
        {
            try
            {
                application.ControlledApplication
                    .DocumentSynchronizedWithCentral
                    -= OnDocumentSynchronized;

                if (_exportExternalEvent != null)
                {
                    _exportExternalEvent.Dispose();
                    _exportExternalEvent = null;
                }

                _exportHandler = null;
                CurrentUIApp = null;
            }
            catch (Exception ex)
            {
                Log("Ошибка OnShutdown: " + ex);
            }

            return Result.Succeeded;
        }

        private void OnDocumentSynchronized(
            object sender,
            DocumentSynchronizedWithCentralEventArgs e)
        {
            try
            {
                Log(
                    "Синхронизация завершена. Статус: "
                    + e.Status);

                if (!ExportSettings.AutoRunAfterSync)
                {
                    Log(
                        "Автоматический режим отключён");
                    return;
                }

                if (e.Document == null)
                {
                    Log(
                        "Экспорт отменён: документ отсутствует");
                    return;
                }

                if (e.Document.IsLinked)
                {
                    Log(
                        "Экспорт отменён: документ является связью");
                    return;
                }

                if (e.Status == null || !string.Equals(e.Status.ToString(),"Succeeded",StringComparison.OrdinalIgnoreCase))
                {
                    Log("Экспорт отменён: синхронизация завершилась " + "неуспешно. Статус: " + e.Status);

                    return;
                }

                if (_exportInProgress)
                {
                    Log("Экспорт уже выполняется");
                    return;
                }

                if (_exportExternalEvent == null)
                {
                    Log(
                        "ExternalEvent не инициализирован");
                    return;
                }

                _exportInProgress = true;

                ExternalEventRequest request =
                    _exportExternalEvent.Raise();

                Log(
                    "ExternalEvent отправлен. Результат: "
                    + request);
            }
            catch (Exception ex)
            {
                _exportInProgress = false;

                Log(
                    "Ошибка OnDocumentSynchronized: "
                    + ex);
            }
        }

        public static void ExportFinished()
        {
            _exportInProgress = false;

            Log(
                "Автоматический экспорт завершён");
        }

        public static void Log(string message)
        {
            try
            {
                string directory =
                    Path.GetDirectoryName(LogPath);

                if (!Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                string line =
                    DateTime.Now.ToString(
                        "yyyy-MM-dd HH:mm:ss.fff")
                    + " | "
                    + message
                    + Environment.NewLine;

                File.AppendAllText(
                    LogPath,
                    line);
            }
            catch
            {
                // Ошибка логирования не должна закрывать Revit
            }
        }
    }
}