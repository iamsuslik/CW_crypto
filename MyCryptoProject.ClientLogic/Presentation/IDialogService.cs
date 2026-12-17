namespace MyCryptoProject.ClientLogic.Presentation
{    public interface IDialogService
    {
        string PickFileToOpen(string title = null);

        string PickFileToSave(string suggestedFileName, string title = null);

        bool Confirm(string text, string title = null);

        bool ShowDialog(object viewModel);
    }

    public sealed class NullDialogService : IDialogService
    {
        public string PickFileToOpen(string title = null) => null;
        public string PickFileToSave(string suggestedFileName, string title = null) => null;
        public bool Confirm(string text, string title = null) => false;
        public bool ShowDialog(object viewModel) => false;
    }
}
