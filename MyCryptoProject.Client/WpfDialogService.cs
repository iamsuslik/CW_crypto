using System;
using System.Windows;
using Microsoft.Win32;
using MyCryptoProject.ClientLogic.Presentation;

namespace MyCryptoProject.Client
{
    internal sealed class WpfDialogService : IDialogService
    {
        private readonly Func<Window> _owner;

        public WpfDialogService(Func<Window> owner) { _owner = owner; }

        private Window Owner => _owner?.Invoke();

        public string PickFileToOpen(string title = null)
        {
            var dialog = new OpenFileDialog { Title = title ?? "Выберите файл", CheckFileExists = true };
            return Show(dialog) ? dialog.FileName : null;
        }

        public string PickFileToSave(string suggestedFileName, string title = null)
        {
            var dialog = new SaveFileDialog { Title = title ?? "Сохранить как", FileName = suggestedFileName ?? "", OverwritePrompt = true };
            return Show(dialog) ? dialog.FileName : null;
        }

        private bool Show(FileDialog dialog)
        {
            Window owner = Owner;
            return (owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog()) == true;
        }

        public bool Confirm(string text, string title = null)
        {
            Window owner = Owner;
            string caption = title ?? "Секретный чат";
            MessageBoxResult result = owner != null
                ? MessageBox.Show(owner, text, caption, MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(text, caption, MessageBoxButton.YesNo, MessageBoxImage.Question);
            return result == MessageBoxResult.Yes;
        }

        public bool ShowDialog(object viewModel)
        {
            switch (viewModel)
            {
                case NewChatViewModel newChat:
                    return new NewChatWindow(newChat) { Owner = Owner }.ShowDialog() == true;
                default:
                    return false;
            }
        }
    }
}
