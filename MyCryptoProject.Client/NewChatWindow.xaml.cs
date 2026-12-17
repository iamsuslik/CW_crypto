using System;
using System.Windows;
using System.Windows.Input;
using MyCryptoProject.ClientLogic.Presentation;

namespace MyCryptoProject.Client
{
    /// <summary>Окно «Новый чат». Логики здесь нет: всё в NewChatViewModel. Окно только закрывается, когда ViewModel просит.</summary>
    public partial class NewChatWindow : Window
    {
        private readonly NewChatViewModel _vm;
        private bool _closing;

        public NewChatWindow(NewChatViewModel vm)
        {
            InitializeComponent();
            _vm = vm;
            DataContext = vm;
            vm.CloseRequested += OnCloseRequested;
            Closing += (_, _) => _closing = true;
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { _vm.CancelCommand.Execute(null); e.Handled = true; } };
        }

        private void OnCloseRequested(object sender, bool created)
        {
            if (_closing) return;
            try { DialogResult = created; }
            catch (InvalidOperationException) { Close(); }
        }
    }
}
