using System.ComponentModel;
using System.Windows;
using MyCryptoProject.ClientLogic.Presentation;

namespace MyCryptoProject.Client
{
    /// <summary>
    /// Окно входа. Логики здесь нет: всё в LoginViewModel. Единственное, что делает код окна, это передаёт пароль:
    /// PasswordBox нельзя привязать напрямую (это сделано в WPF намеренно, чтобы пароль не лежал в обычном свойстве).
    /// </summary>
    public partial class LoginWindow : Window
    {
        private readonly LoginViewModel _vm;

        public LoginWindow(LoginViewModel vm)
        {
            InitializeComponent();
            _vm = vm;
            DataContext = vm;
            vm.PropertyChanged += OnViewModelChanged;
            Loaded += (_, _) => LoginBox.Focus();
        }

        private void OnPasswordChanged(object sender, RoutedEventArgs e) => _vm.Password = PasswordInput.Password;

        /// <summary>Если ViewModel стёрла пароль (после входа), очищаем и поле.</summary>
        private void OnViewModelChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LoginViewModel.Password) && _vm.Password.Length == 0 && PasswordInput.Password.Length != 0)
                PasswordInput.Clear();
        }
    }
}
