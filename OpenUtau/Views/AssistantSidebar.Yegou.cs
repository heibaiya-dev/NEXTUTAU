using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views;

public partial class AssistantSidebar
{
    private YegouSetupPanel? quickSetup;
    private bool applyingModel;

    private void PromptSetup() => ShowSetup();

    /// <summary>配置完模型后，原会话可能仍指向一条已失效的配置。</summary>
    private void RefreshAfterSettings()
    {
        var chat = ViewModel.Chat;
        chat.RefreshModelStatus();
        if (!chat.IsModelConfigured && AgentModelCatalog.Selected is { IsValid: true } selected)
            chat.SelectModel(selected.Id);
    }

    private void ConfigureYegou(object? sender, RoutedEventArgs e) => ShowSetup();

    /// <summary>只响应用户的明确选择，不在打开侧栏或发送未配置的消息时调用浏览器。</summary>
    private async void AuthorizeYegou(object? sender, RoutedEventArgs e)
    {
        var panel = ShowSetup();
        if (panel != null && !YegouApi.IsConnected) await panel.AuthorizeAsync();
    }

    private void RegisterYegou(object? sender, RoutedEventArgs e)
    {
        var panel = ShowSetup();
        if (panel != null && !YegouApi.IsConnected) panel.OpenRegistration();
    }

    /// <summary>复用引导的接入控件。仅在选定计费分组后才会保存可用模型。</summary>
    private YegouSetupPanel? ShowSetup()
    {
        if (quickSetup != null || ViewModel.Chat.IsRunning) return null;
        ModelPopup.IsOpen = false;
        ViewModel.Chat.ShowHistory = ViewModel.Chat.ShowTools = false;
        ViewModel.IsTaskCenterOpen = false;
        AgentSetupError.IsVisible = AgentSetupUse.IsVisible = false;
        YegouSetupPanel panel = new();
        quickSetup = panel;
        panel.Changed += UpdateSetup;
        panel.AutoUseRequested += ApplyModel;
        AgentSetupHost.Content = panel;
        AgentMain.IsVisible = false;
        AgentSetupLayer.IsVisible = true;
        AgentSetupScroll.ScrollToHome();
        AgentSetupLater.Focus();
        panel.RefreshSession();
        return panel;
    }

    private void UpdateSetup()
    {
        if (quickSetup == null) return;
        AgentSetupUse.IsVisible = quickSetup.Ready;
        if (!applyingModel) AgentSetupError.IsVisible = false;
        AgentSetupHint.Text = !YegouApi.IsConnected
            ? "还没有可用模型。要注册野狗 API，还是授权已有账号？授权后会自动获取并配置模型。"
            : quickSetup.Busy ? "正在获取账号的模型列表。多个分组可用时，请确认计费分组。"
            : "选择分组后会自动匹配对话模型。确认使用后返回原会话，草稿不会自动发送。";
    }

    private void UseYegou(object? sender, RoutedEventArgs e) => ApplyModel();

    /// <summary>更新默认模型和当前会话，不自动重发用户输入。</summary>
    private void ApplyModel()
    {
        if (applyingModel || quickSetup is not { Ready: true } panel) return;
        applyingModel = true;
        try
        {
            var chosen = panel.Selection(save: true);
            if (AgentModelCatalog.Select(chosen.Id) == null) throw new InvalidOperationException();
            ViewModel.Chat.RefreshModelStatus();
            if (!ViewModel.Chat.SelectModel(chosen.Id)) throw new InvalidOperationException();
            HideSetup();
        }
        catch (Exception error)
        {
            if (quickSetup != panel) return;
            AgentSetupError.Text = error is ArgumentException ? error.Message : "模型未能启用，请检查账号权限和本地设置后重试。";
            AgentSetupError.IsVisible = true;
            AgentSetupError.BringIntoView();
        }
        finally { applyingModel = false; }
    }

    private void HideSetup(bool restoreFocus = true)
    {
        if (quickSetup is not { } panel) return;
        quickSetup = null;
        panel.Changed -= UpdateSetup;
        panel.AutoUseRequested -= ApplyModel;
        panel.Clear();
        AgentSetupHost.Content = null;
        AgentSetupLayer.IsVisible = false;
        AgentMain.IsVisible = true;
        if (!restoreFocus) return;
        ViewModel.Chat.RefreshModelStatus();
        Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
    }

    private void CloseSetup(object? sender, RoutedEventArgs e) => HideSetup();
    private void OtherServices(object? sender, RoutedEventArgs e)
    {
        HideSetup();
        OpenModelSettings();
    }

    private void OnSetupKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        HideSetup();
    }
}
