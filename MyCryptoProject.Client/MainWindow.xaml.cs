using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using MyCryptoProject.ClientLogic.Presentation;

namespace MyCryptoProject.Client
{
    /// <summary>
    /// Главное окно. Логики здесь нет: всё в MainViewModel. Единственное, что делает само окно: прокручивает ленту
    /// переписки к последнему сообщению, когда оно появляется (это забота внешнего вида, а не логики).
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _vm;
        private ObservableCollection<MessageItem> _watched;

        public MainWindow(MainViewModel viewModel)
        {
            InitializeComponent();
            _vm = viewModel;
            DataContext = viewModel;
            _vm.Chats.PropertyChanged += OnChatsPropertyChanged;
            Watch(_vm.Chats.Conversation);
            Closed += (_, _) => { _vm.Chats.PropertyChanged -= OnChatsPropertyChanged; Unwatch(); };
        }

        private void OnChatsPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ChatsViewModel.Conversation)) Watch(_vm.Chats.Conversation);
        }

        private void Watch(ConversationViewModel conversation)
        {
            Unwatch();
            if (conversation == null) return;
            _watched = conversation.Items;
            _watched.CollectionChanged += OnItemsChanged;
            ScrollToEnd();
        }

        private void Unwatch()
        {
            if (_watched != null) _watched.CollectionChanged -= OnItemsChanged;
            _watched = null;
        }

        private void OnItemsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Add || e.Action == NotifyCollectionChangedAction.Reset) ScrollToEnd();
        }

        private void ScrollToEnd()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new System.Action(() =>
            {
                int n = MessageList.Items.Count;
                if (n > 0) MessageList.ScrollIntoView(MessageList.Items[n - 1]);
            }));
        }
    }
}
