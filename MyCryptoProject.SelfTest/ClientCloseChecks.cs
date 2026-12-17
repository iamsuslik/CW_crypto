using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Presentation;
using MyCryptoProject.Core.Enums;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;
using Env = ClientAppChecks.Env;
using Duo = ClientConversationChecks.Duo;

public static class ClientCloseChecks
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        string dir = ClientConversationChecks.TempDir();
        var d = await Duo.CreateAsync(env, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);

        var mainA = new MainViewModel(d.A.App, d.A.Ctx, d.A.Dlg);
        var mainB = new MainViewModel(d.B.App, d.B.Ctx, d.B.Dlg);
        await ClientAppChecks.Until(() => mainA.Chats.Chats.Count == 1 && mainB.Chats.Chats.Count == 1);
        mainA.Chats.SelectedChat = mainA.Chats.Chats[0];
        mainB.Chats.SelectedChat = mainB.Chats.Chats[0];
        var a = mainA.Chats.Conversation;

        // ничего не идёт
        check("Закрытие: пока ничего не идёт, работы нет", !mainA.HasActiveWork && !mainA.Chats.HasActiveWork && !a.HasActiveWork && a.ActiveWorkText == "");
        check("Закрытие: пока ничего не идёт, вопрос не задаётся", mainA.ConfirmLeave("закрыть программу") && d.A.Dlg.ConfirmCalls == 0);

        // идёт шифрование
        string large = ClientConversationChecks.MakeFile(dir, "крупный.bin", 48 * 1024 * 1024, zeros: true);
        d.A.Dlg.OpenPath = large;
        a.PickFileCommand.Execute(null);
        Task enc = a.EncryptCommand.ExecuteAsync();
        check("Шифрование: работа видна", await ClientAppChecks.Until(() => a.IsEncrypting && a.EncryptProgress > 0) && mainA.HasActiveWork);
        check("Шифрование: описание называет собеседника и работу", mainA.Chats.ActiveWorkText == d.B.Login + ": шифрование");

        d.A.Dlg.ConfirmAnswer = false;
        bool left = mainA.ConfirmLeave("закрыть программу");
        check("Шифрование: на закрытие задан вопрос, ответ «Нет» оставляет программу открытой",
            !left && d.A.Dlg.ConfirmCalls == 1 && d.A.Dlg.LastConfirm.Contains("закрыть программу") && d.A.Dlg.LastConfirm.Contains("шифрование") && d.A.Dlg.LastConfirm.Contains(d.B.Login));
        await mainA.LogoutCommand.ExecuteAsync();
        check("Шифрование: «Выйти» с ответом «Нет» ничего не делает", d.A.App.Current != null && a.IsEncrypting && d.A.Dlg.ConfirmCalls == 2 && d.A.Dlg.LastConfirm.Contains("выйти"));

        a.CancelEncryptCommand.Execute(null);
        await enc;
        check("Шифрование: после отмены работы нет, вопрос больше не нужен", !mainA.HasActiveWork && mainA.ConfirmLeave("выйти") && d.A.Dlg.ConfirmCalls == 2);
        a.ClearAttachmentCommand.Execute(null);

        // идёт отправка
        string mid = ClientConversationChecks.MakeFile(dir, "средний.bin", 1024 * 1024);
        d.A.Dlg.OpenPath = mid;
        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        d.A.Net.DelayMs = 250;
        Task send = a.SendCommand.ExecuteAsync();
        check("Отправка: работа видна", await ClientAppChecks.Until(() => a.IsSending && a.SendProgress > 0) && mainA.HasActiveWork && mainA.Chats.ActiveWorkText == d.B.Login + ": отправка");
        a.CancelSendCommand.Execute(null);
        await send;
        d.A.Net.DelayMs = 0;
        check("Отправка: после отмены работы нет", !mainA.HasActiveWork);

        // идёт приём (у Боба)
        await a.SendCommand.ExecuteAsync();
        var frags = d.A.Net.Sent.ToArray();
        var lastId = frags[^1].Req.MessageId;
        var ofLast = frags.Where(x => x.Req.MessageId == lastId).ToArray();
        for (int i = 0; i < Math.Min(4, ofLast.Length - 1); i++)
        {
            var (chat, r) = ofLast[i];
            await d.B.Ctx.Receive.OnFragmentAsync(new IncomingFragment(chat, r.MessageId, d.A.UserId, r.Index, r.Total, r.Version, r.Iv, r.Delta, r.Payload));
        }
        var b = mainB.Chats.Conversation;
        check("Приём: у получателя работа видна", await ClientAppChecks.Until(() => mainB.HasActiveWork) && mainB.Chats.ActiveWorkText == d.A.Login + ": приём");
        d.B.Dlg.ConfirmAnswer = false;
        check("Приём: на закрытие задан вопрос", !mainB.ConfirmLeave("закрыть программу") && d.B.Dlg.ConfirmCalls == 1 && d.B.Dlg.LastConfirm.Contains("приём"));
        var incoming = b.Items.First(i => i.Status == MyCryptoProject.ClientLogic.Storage.MessageStatus.Receiving);
        await b.CancelReceiveCommand.ExecuteAsync(incoming);
        check("Приём: после отмены работы нет", await ClientAppChecks.Until(() => !mainB.HasActiveWork));

        // выход с подтверждением во время шифрования
        d.A.Dlg.OpenPath = large;
        a.ClearAttachmentCommand.Execute(null);
        a.PickFileCommand.Execute(null);
        Task enc2 = a.EncryptCommand.ExecuteAsync();
        await ClientAppChecks.Until(() => a.IsEncrypting && a.EncryptProgress > 0);
        int signedOut = 0;
        
        d.A.App.SignedOut += (_, _) => { Interlocked.Increment(ref signedOut); mainA.Dispose(); };
        d.A.Dlg.ConfirmAnswer = true;
        int callsBefore = d.A.Dlg.ConfirmCalls;
        await mainA.LogoutCommand.ExecuteAsync();
        check("Выход: ответ «Да», вопрос задан один раз, сеанс закончен", d.A.Dlg.ConfirmCalls == callsBefore + 1 && d.A.App.Current == null && await ClientAppChecks.Until(() => signedOut == 1));
        bool ended = await Task.WhenAny(enc2, Task.Delay(8000)) == enc2;
        check("Выход: прерванное шифрование завершилось без ошибки", ended && enc2.Status == TaskStatus.RanToCompletion);
        check("Выход: прерванное шифрование ничего не подготовило к отправке", !a.IsPrepared && !a.IsEncrypting);
        check("Выход: временные файлы шифрования убраны", ClientConversationChecks.EncFiles(d.A) == 0);

        mainB.Dispose();
        d.A.Vm.Dispose(); d.B.Vm.Dispose();
        try { Directory.Delete(dir, true); } catch { }
    }
}
