using System;
using Autodesk.Revit.UI;
using FamilyTransfer.ViewModels;
using FamilyTransfer.Views;

namespace FamilyTransfer
{
    public sealed class ExportExternalEventHandler
        : IExternalEventHandler
    {
        public void Execute(UIApplication application)
        {
            try
            {
                UIDocument uiDocument = application.ActiveUIDocument;

                if (uiDocument == null || uiDocument.Document == null)
                {
                    App.Log("Автоматический экспорт отменён: " + "активный документ отсутствует");
                    App.ExportFinished();
                    return;
                }

                ExportViewModel viewModel = new ExportViewModel(uiDocument) { ShouldStartImmediately = true };

                ExportWindow window = new ExportWindow { DataContext = viewModel };

                window.Closed += delegate
                {
                    App.ExportFinished();
                };

                window.Show();

                if (viewModel.StartCommand.CanExecute(null))
                    viewModel.StartCommand.Execute(null);
            }
            catch (Exception ex)
            {
                App.Log("Ошибка автоматического экспорта: " + ex);

                App.ExportFinished();
            }
        }

        public string GetName()
        {
            return "Revit To MySQL automatic export";
        }
    }
}