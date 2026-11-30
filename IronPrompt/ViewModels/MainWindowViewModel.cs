// Copyright 2026 Arda Ceylan
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using IronPrompt.Models;
using IronPrompt.Services;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace IronPrompt.ViewModels;


public enum MessagePartType
{
    Text,
    Code,
    Header,
    Separator,
    Table
}

public partial class TableRowViewModel : ObservableObject
{
    public ObservableCollection<string> Cells { get; } = new();
}

public partial class MessagePartViewModel : ObservableObject
{
    [ObservableProperty]
    private MessagePartType _type;

    [ObservableProperty]
    private string _content = string.Empty;

    [ObservableProperty]
    private int _headerLevel = 3;

    public ObservableCollection<string> TableHeaders { get; } = new();
    public ObservableCollection<TableRowViewModel> TableRows { get; } = new();
}

public partial class ChatMessageViewModel : ObservableObject
{
    [ObservableProperty]
    private string _senderName = string.Empty;

    [ObservableProperty]
    private bool _isUser;

    [ObservableProperty]
    private string _thinkingText = string.Empty;

    [ObservableProperty]
    private bool _isThinking;

    [ObservableProperty]
    private bool _hasThinking;

    [ObservableProperty]
    private bool _isWaiting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExecutionSummary))]
    private string _executionSummary = string.Empty;
    public bool HasExecutionSummary => !string.IsNullOrEmpty(ExecutionSummary);
    public bool IsPendingTurn { get; set; }
    public bool InterpretThinkingTags { get; set; } = true;

    public ObservableCollection<MessagePartViewModel> Parts { get; } = new();
    public ObservableCollection<string> ImagePaths { get; } = new();

    private StringBuilder _rawAccumulator = new();
    private StringBuilder _thinkingAccumulator = new();

    public string GetRawContent() => _rawAccumulator.ToString();

    public void SetRawContent(string content)
    {
        _rawAccumulator.Clear();
        _thinkingAccumulator.Clear();
        AppendAndParse(content);
    }

    private static bool IsSeparatorLine(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith("|") || !trimmed.EndsWith("|")) return false;
        
        foreach (var c in trimmed)
        {
            if (c != '|' && c != '-' && c != ':' && c != ' ' && c != '\r' && c != '\n' && c != '\t')
            {
                return false;
            }
        }
        return true;
    }

    public void AppendAndParse(string newText, string thinkingText = "")
    {
        IsWaiting = false;

        // If we got dedicated thinking text from Ollama's "thinking" field
        if (!string.IsNullOrEmpty(thinkingText))
        {
            HasThinking = true;
            IsThinking = true;
            _thinkingAccumulator.Append(thinkingText);
            ThinkingText = _thinkingAccumulator.ToString().Trim();
            return;
        }

        // If we were thinking but now we receive actual response text, transition IsThinking to false
        if (IsThinking && string.IsNullOrEmpty(thinkingText) && !string.IsNullOrEmpty(newText))
        {
            IsThinking = false;
        }

        _rawAccumulator.Append(newText);
        string fullText = _rawAccumulator.ToString();

        string actualContent = fullText;
        string thinking = ThinkingText;
        bool isThinkingActive = IsThinking;
        bool hasThinkingText = HasThinking;

        int thinkStart = InterpretThinkingTags ? fullText.IndexOf("<think>", StringComparison.OrdinalIgnoreCase) : -1;
        int tagLength = 7;
        int endTagLength = 8;
        string endTag = "</think>";

        if (InterpretThinkingTags && thinkStart < 0)
        {
            thinkStart = fullText.IndexOf("<thought>", StringComparison.OrdinalIgnoreCase);
            if (thinkStart >= 0)
            {
                tagLength = 9;
                endTagLength = 10;
                endTag = "</thought>";
            }
            else
            {
                thinkStart = fullText.IndexOf("<thinking>", StringComparison.OrdinalIgnoreCase);
                if (thinkStart >= 0)
                {
                    tagLength = 10;
                    endTagLength = 11;
                    endTag = "</thinking>";
                }
            }
        }

        if (thinkStart >= 0)
        {
            hasThinkingText = true;
            int thinkEnd = fullText.IndexOf(endTag, thinkStart, StringComparison.OrdinalIgnoreCase);
            if (thinkEnd >= 0)
            {
                thinking = fullText.Substring(thinkStart + tagLength, thinkEnd - (thinkStart + tagLength)).Trim();
                actualContent = fullText.Substring(thinkEnd + endTagLength);
                isThinkingActive = false;
            }
            else
            {
                thinking = fullText.Substring(thinkStart + tagLength).Trim();
                actualContent = string.Empty;
                isThinkingActive = true;
            }
        }

        if (ThinkingText != thinking) ThinkingText = thinking;
        if (IsThinking != isThinkingActive) IsThinking = isThinkingActive;
        if (HasThinking != hasThinkingText) HasThinking = hasThinkingText;

        var codeSegments = actualContent.Split(new[] { "```" }, StringSplitOptions.None);
        var newParts = new System.Collections.Generic.List<MessagePartViewModel>();

        for (int i = 0; i < codeSegments.Length; i++)
        {
            var segmentText = codeSegments[i];
            bool isCodeMode = i % 2 != 0;

            if (isCodeMode)
            {
                if (segmentText.Contains('\n'))
                {
                    int firstNewLine = segmentText.IndexOf('\n');
                    segmentText = segmentText.Substring(firstNewLine + 1);
                }
                newParts.Add(new MessagePartViewModel
                {
                    Type = MessagePartType.Code,
                    Content = segmentText
                });
            }
            else
            {
                var lines = segmentText.Split('\n');
                var currentParagraph = new StringBuilder();
                bool inTableMode = false;
                MessagePartViewModel? currentTablePart = null;

                for (int j = 0; j < lines.Length; j++)
                {
                    var line = lines[j];
                    var trimmedLine = line.Trim();

                    // If currently reading table rows
                    if (inTableMode)
                    {
                        if (trimmedLine.StartsWith("|") && trimmedLine.EndsWith("|"))
                        {
                            var cells = line.Split('|');
                            var rowVm = new TableRowViewModel();
                            for (int k = 1; k < cells.Length - 1; k++)
                            {
                                rowVm.Cells.Add(cells[k].Trim());
                            }
                            currentTablePart!.TableRows.Add(rowVm);
                            continue;
                        }
                        else
                        {
                            // Table has ended, add it and switch off table mode
                            newParts.Add(currentTablePart!);
                            currentTablePart = null;
                            inTableMode = false;
                            // Fall through to process this line as normal text
                        }
                    }

                    // Check if a new table block starts
                    if (!inTableMode && trimmedLine.StartsWith("|") && trimmedLine.EndsWith("|") && j + 1 < lines.Length && IsSeparatorLine(lines[j + 1]))
                    {
                        // Flush any pending text paragraph
                        if (currentParagraph.Length > 0)
                        {
                            newParts.Add(new MessagePartViewModel
                            {
                                Type = MessagePartType.Text,
                                Content = currentParagraph.ToString().TrimEnd('\r', '\n')
                            });
                            currentParagraph.Clear();
                        }

                        currentTablePart = new MessagePartViewModel { Type = MessagePartType.Table };
                        
                        // Parse headers
                        var cells = line.Split('|');
                        for (int k = 1; k < cells.Length - 1; k++)
                        {
                            currentTablePart.TableHeaders.Add(cells[k].Trim());
                        }

                        j++; // Skip the separator line
                        inTableMode = true;
                        continue;
                    }

                    // Normal markdown line processing
                    if (trimmedLine == "---" || trimmedLine == "___" || trimmedLine == "***")
                    {
                        if (currentParagraph.Length > 0)
                        {
                            newParts.Add(new MessagePartViewModel
                            {
                                Type = MessagePartType.Text,
                                Content = currentParagraph.ToString().TrimEnd('\r', '\n')
                            });
                            currentParagraph.Clear();
                        }
                        
                        newParts.Add(new MessagePartViewModel
                        {
                            Type = MessagePartType.Separator,
                            Content = "---"
                        });
                    }
                    else if (trimmedLine.StartsWith("#### ") || trimmedLine.StartsWith("### ") || trimmedLine.StartsWith("## ") || trimmedLine.StartsWith("# "))
                    {
                        if (currentParagraph.Length > 0)
                        {
                            newParts.Add(new MessagePartViewModel
                            {
                                Type = MessagePartType.Text,
                                Content = currentParagraph.ToString().TrimEnd('\r', '\n')
                            });
                            currentParagraph.Clear();
                        }

                        int level = 3;
                        if (trimmedLine.StartsWith("# ")) level = 1;
                        else if (trimmedLine.StartsWith("## ")) level = 2;
                        else if (trimmedLine.StartsWith("#### ")) level = 4;

                        var headerText = trimmedLine.TrimStart('#').Trim();

                        newParts.Add(new MessagePartViewModel
                        {
                            Type = MessagePartType.Header,
                            Content = headerText,
                            HeaderLevel = level
                        });
                    }
                    else
                    {
                        currentParagraph.Append(line);
                        if (j < lines.Length - 1)
                        {
                            currentParagraph.Append('\n');
                        }
                    }
                }

                // If table is still open when segment ends
                if (inTableMode && currentTablePart != null)
                {
                    newParts.Add(currentTablePart);
                }

                if (currentParagraph.Length > 0)
                {
                    var remainingText = currentParagraph.ToString().TrimEnd('\r', '\n');
                    if (!string.IsNullOrEmpty(remainingText))
                    {
                        newParts.Add(new MessagePartViewModel
                        {
                            Type = MessagePartType.Text,
                            Content = remainingText
                        });
                    }
                }
            }
        }

        for (int i = 0; i < newParts.Count; i++)
        {
            if (i < Parts.Count)
            {
                if (Parts[i].Type != newParts[i].Type || 
                    Parts[i].Content != newParts[i].Content || 
                    Parts[i].HeaderLevel != newParts[i].HeaderLevel)
                {
                    Parts[i].Type = newParts[i].Type;
                    Parts[i].Content = newParts[i].Content;
                    Parts[i].HeaderLevel = newParts[i].HeaderLevel;
                }

                // Sync collections if this is a Table part
                if (Parts[i].Type == MessagePartType.Table)
                {
                    Parts[i].TableHeaders.Clear();
                    foreach (var h in newParts[i].TableHeaders)
                    {
                        Parts[i].TableHeaders.Add(h);
                    }

                    Parts[i].TableRows.Clear();
                    foreach (var r in newParts[i].TableRows)
                    {
                        Parts[i].TableRows.Add(r);
                    }
                }
            }
            else
            {
                Parts.Add(newParts[i]);
            }
        }

        while (Parts.Count > newParts.Count)
        {
            Parts.RemoveAt(Parts.Count - 1);
        }
    }
}

public partial class ChatSessionViewModel : ObservableObject
{
    [ObservableProperty]
    private string _id = string.Empty;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _subtitle = string.Empty;

    partial void OnSubtitleChanged(string value)
    {
        Save();
    }

    [ObservableProperty]
    private double _scrollOffset;

    [ObservableProperty]
    private bool _isEditing;

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();

    private Action<ChatSessionViewModel>? _saveCallback;

    public void Initialize(Action<ChatSessionViewModel> saveCallback)
    {
        _saveCallback = saveCallback;
    }

    public void Save()
    {
        _saveCallback?.Invoke(this);
    }

    public ChatSessionData ToData()
    {
        var data = new ChatSessionData
        {
            Id = this.Id,
            Title = this.Title,
            Subtitle = this.Subtitle,
            ScrollOffset = this.ScrollOffset,
            Messages = new System.Collections.Generic.List<ChatMessageData>()
        };

        foreach (var msg in this.Messages)
        {
            if (msg.IsPendingTurn) continue;
            var msgData = new ChatMessageData
            {
                SenderName = msg.SenderName,
                IsUser = msg.IsUser,
                RawContent = msg.GetRawContent(),
                ExecutionSummary = msg.ExecutionSummary
            };
            foreach (var path in msg.ImagePaths)
            {
                msgData.ImagePaths.Add(path);
            }
            data.Messages.Add(msgData);
        }

        return data;
    }

    [RelayCommand]
    private void StartRename()
    {
        IsEditing = true;
    }

    [RelayCommand]
    private void EndRename()
    {
        IsEditing = false;
        if (string.IsNullOrWhiteSpace(Title))
        {
            Title = MainWindowViewModel.CurrentLanguageStatic == "tr" ? "İsimsiz Sohbet" : "Unnamed Chat";
        }
        Save();
    }
}

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    public static string CurrentLanguageStatic { get; set; } = 
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("tr", System.StringComparison.OrdinalIgnoreCase) ? "tr" : "en";

    [ObservableProperty]
    private string _currentLanguage = 
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("tr", System.StringComparison.OrdinalIgnoreCase) ? "tr" : "en"; // "tr" or "en"

    partial void OnCurrentLanguageChanged(string value)
    {
        CurrentLanguageStatic = value;
        RefreshLocalizedStrings();
    }


    public void RefreshLocalizedStrings()
    {
        OnPropertyChanged(nameof(SohbetlerTitle));
        OnPropertyChanged(nameof(YeniSohbetButton));
        OnPropertyChanged(nameof(YenidenAdlandirMenu));
        OnPropertyChanged(nameof(SohbetiSilMenu));
        OnPropertyChanged(nameof(GemmaSorPlaceholder));
        OnPropertyChanged(nameof(GonderButton));
        OnPropertyChanged(nameof(SeciliSohbetYok));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(DusunmeSureciHeader));
        OnPropertyChanged(nameof(DusunuyorText));
        OnPropertyChanged(nameof(TamamlandiText));
        OnPropertyChanged(nameof(GemmaYanitHazirliyor));
        OnPropertyChanged(nameof(KopyalaText));
        OnPropertyChanged(nameof(KopyalandiText));
        OnPropertyChanged(nameof(KodBloguHeader));
        OnPropertyChanged(nameof(OllamaOfflineWarning));
        OnPropertyChanged(nameof(ImageAttachTooltip));
        OnPropertyChanged(nameof(SettingsTitle));
        OnPropertyChanged(nameof(AutoScrollLabel));
        OnPropertyChanged(nameof(LanguageLabel));
        OnPropertyChanged(nameof(CloseButton));
        OnPropertyChanged(nameof(ModelVisionWarningText));
        OnPropertyChanged(nameof(ModelYonetimiTitle));
        OnPropertyChanged(nameof(YukluModellerTab));
        OnPropertyChanged(nameof(ModelIndirTab));
        OnPropertyChanged(nameof(ModelKutuphanesiLinkText));
        OnPropertyChanged(nameof(ModelBulunamadiMessage));
        OnPropertyChanged(nameof(ModelAdiGirinPlaceholder));
        OnPropertyChanged(nameof(IndirButton));
        OnPropertyChanged(nameof(BoyutLabel));
        OnPropertyChanged(nameof(GecersizModelWarning));
        OnPropertyChanged(nameof(ConfirmDeleteTitle));
        OnPropertyChanged(nameof(ConfirmDeletePrompt));
        OnPropertyChanged(nameof(IptalButton));
        OnPropertyChanged(nameof(SilButton));
        OnPropertyChanged(nameof(DownloadModelTipMessage));
        
        if (SelectedSession != null && SelectedSession.Id == "loading")

        {
            SelectedSession.Title = CurrentLanguage == "tr" ? "Yükleniyor..." : "Loading...";
        }
    }

    public string SohbetlerTitle => CurrentLanguage == "tr" ? "Sohbetler" : "Chats";
    public string YeniSohbetButton => CurrentLanguage == "tr" ? "Yeni Sohbet" : "New Chat";
    public string YenidenAdlandirMenu => CurrentLanguage == "tr" ? "Yeniden Adlandır" : "Rename";
    public string SohbetiSilMenu => CurrentLanguage == "tr" ? "Sohbeti Sil" : "Delete Chat";
    public string GemmaSorPlaceholder
    {
        get
        {
            var modelName = string.IsNullOrWhiteSpace(SelectedSession?.Subtitle) ? "gemma4:e4b" : SelectedSession.Subtitle;
            return CurrentLanguage == "tr" 
                ? $"{modelName} modeline sor..." 
                : $"Ask {modelName}...";
        }
    }
    public string GonderButton => CurrentLanguage == "tr" ? "Gönder" : "Send";
    public string SeciliSohbetYok => CurrentLanguage == "tr" ? "Seçili Sohbet Yok" : "No Chat Selected";
    public string ModelLabel => IsHarnessMode ? "Principal:" : "Model:";
    public string DusunmeSureciHeader => CurrentLanguage == "tr" ? "Düşünme Süreci" : "Thinking Process";
    public string DusunuyorText => CurrentLanguage == "tr" ? "Düşünüyor..." : "Thinking...";
    public string TamamlandiText => CurrentLanguage == "tr" ? "Tamamlandı" : "Completed";
    public string GemmaYanitHazirliyor
    {
        get
        {
            var modelName = string.IsNullOrWhiteSpace(SelectedSession?.Subtitle) ? "gemma4:e4b" : SelectedSession.Subtitle;
            return CurrentLanguage == "tr" 
                ? $"{modelName} yanıt hazırlıyor ve düşünüyor..." 
                : $"{modelName} is thinking and preparing a response...";
        }
    }
    public string KopyalaText => CurrentLanguage == "tr" ? "Kopyala" : "Copy";
    public string KopyalandiText => CurrentLanguage == "tr" ? "Kopyalandı!" : "Copied!";
    public string KodBloguHeader => CurrentLanguage == "tr" ? "KOD BLOĞU" : "CODE BLOCK";
    public string OllamaOfflineWarning => IsHarnessMode ? "Harness unavailable. Check the local bridge and restart deliberately." : CurrentLanguage == "tr" 
        ? "Ollama çalışmıyor! Lütfen arka planda Ollama uygulamasını başlatın..." 
        : "Ollama is not running! Please start the Ollama application in the background...";
    public string ImageAttachTooltip => CurrentLanguage == "tr"
        ? "Görsel Ekle (Pano Ctrl+V / Sürükle Bırak)"
        : "Attach Image (Clipboard Ctrl+V / Drag & Drop)";

    public string SettingsTitle => CurrentLanguage == "tr" ? "Ayarlar" : "Settings";
    public string AutoScrollLabel => CurrentLanguage == "tr" ? "Modelden cevap geldikçe aşağı kaydır" : "Scroll down as model answers";
    public string LanguageLabel => CurrentLanguage == "tr" ? "Dil Seçimi:" : "Language Selection:";
    public string CloseButton => CurrentLanguage == "tr" ? "Kapat" : "Close";

    public string AppVersionText
    {
        get
        {
            var version = typeof(MainWindowViewModel).Assembly.GetName().Version;
            string versionStr = version != null 
                ? $"v{version.Major}.{version.Minor}.{version.Build}" 
                : "v1.2.0";
            return $"IronPrompt {versionStr} • Built with";
        }
    }

    public string AppLicenseText => "(Apache 2.0 License)";

    public string ModelYonetimiTitle => CurrentLanguage == "tr" ? "Model Yönetimi" : "Model Management";
    public string YukluModellerTab => CurrentLanguage == "tr" ? "Yüklü Modeller" : "Installed Models";
    public string ModelIndirTab => CurrentLanguage == "tr" ? "Model İndir" : "Download Model";
    public string ModelKutuphanesiLinkText => CurrentLanguage == "tr" 
        ? "Daha fazla model için Ollama model kütüphanesini ziyaret edin:" 
        : "For more models, visit the Ollama model library:";
    public string ModelBulunamadiMessage => CurrentLanguage == "tr" 
        ? "Yüklü model bulunamadı. Lütfen 'Model İndir' sekmesinden yeni bir model yükleyin." 
        : "No installed models found. Please download a model from the 'Download Model' tab.";
    public string ModelAdiGirinPlaceholder => CurrentLanguage == "tr" ? "Model adı girin (örn: llama3)..." : "Enter model name (e.g., gemma4)...";
    public string IndirButton => CurrentLanguage == "tr" ? "İndir" : "Download";
    public string BoyutLabel => CurrentLanguage == "tr" ? "Boyut:" : "Size:";
    public string GecersizModelWarning => CurrentLanguage == "tr"
        ? "Seçilen model bilgisayarınızda yüklü değil! Lütfen modeli indirin veya başka bir model seçin."
        : "The selected model is not installed! Please download it or select another model.";

    public string ConfirmDeleteTitle => CurrentLanguage == "tr" ? "Modeli Sil" : "Delete Model";
    public string ConfirmDeletePrompt => CurrentLanguage == "tr" 
        ? $"'{DeleteModelName}' modelini silmek istediğinize emin misiniz?\nBu işlem geri alınamaz." 
        : $"Are you sure you want to delete '{DeleteModelName}'?\nThis action cannot be undone.";
    public string IptalButton => CurrentLanguage == "tr" ? "İptal" : "Cancel";
    public string SilButton => CurrentLanguage == "tr" ? "Sil" : "Delete";

    public string DownloadModelTipMessage => CurrentLanguage == "tr"
        ? "💡 Belirli bir sürüm indirmek için model:etiket formatını kullanabilirsiniz (örn: gemma4:e4b)"
        : "💡 You can use model:tag format to download specific versions (e.g., gemma4:e4b)";


    [ObservableProperty]
    private bool _isModelVisionCompatible = true;

    partial void OnIsModelVisionCompatibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAttachmentEnabled));
    }

    [ObservableProperty]
    private bool _showModelVisionWarning;

    public string ModelVisionWarningText => CurrentLanguage == "tr"
        ? "Seçili model görsel girdisini desteklememektedir!"
        : "The selected model does not support image input!";

    private System.Threading.CancellationTokenSource? _warningCts;

    private void ShowVisionWarning()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ShowModelVisionWarning = true;
        });

        _warningCts?.Cancel();
        _warningCts = new System.Threading.CancellationTokenSource();
        var token = _warningCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(5000, token);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ShowModelVisionWarning = false;
                });
            }
            catch (TaskCanceledException) { }
        }, token);
    }

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private bool _isModelManagerOpen;

    [ObservableProperty]
    private bool _isDeleteConfirmationOpen;

    [ObservableProperty]
    private string _deleteModelName = string.Empty;

    partial void OnDeleteModelNameChanged(string value)
    {
        OnPropertyChanged(nameof(ConfirmDeletePrompt));
    }

    [ObservableProperty]
    private int _selectedModelTab = 0; // 0 = Local Models, 1 = Download

    partial void OnSelectedModelTabChanged(int value)
    {
        HasDownloadError = false;
        DownloadStatus = string.Empty;
    }

    public ObservableCollection<OllamaModel> LocalModels { get; } = new();

    [ObservableProperty]
    private string _modelSearchQuery = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseModelManagerCommand))]
    private bool _isDownloadingModel;

    [ObservableProperty]
    private string _downloadModelName = string.Empty;

    [ObservableProperty]
    private double _downloadProgress;

    [ObservableProperty]
    private string _downloadProgressPercentage = "0%";

    [ObservableProperty]
    private string _downloadStatus = string.Empty;

    [ObservableProperty]
    private bool _hasDownloadError;

    [ObservableProperty]
    private bool _autoScrollEnabled = true;


    public ObservableCollection<string> PendingImagePaths { get; } = new();

    [RelayCommand]
    private void RemovePendingImage(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Görsel temizleme hatası: {ex.Message}");
        }
        PendingImagePaths.Remove(path);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsOpen = false;
    }

    [ObservableProperty]
    private bool _isOllamaOnline = true;

    partial void OnIsOllamaOnlineChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendPrompt));
        OnPropertyChanged(nameof(CanManageModels));
        OnPropertyChanged(nameof(IsAttachmentEnabled));
    }

    partial void OnIsGeneratingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSwitchSession));
        OnPropertyChanged(nameof(CanSendPrompt));
        OnPropertyChanged(nameof(CanManageModels));
        OnPropertyChanged(nameof(IsAttachmentEnabled));
    }

    public bool CanSendPrompt => IsOllamaOnline && !IsGenerating;

    public bool IsAttachmentEnabled => !IsHarnessMode && IsModelVisionCompatible && CanSendPrompt;
    public bool CanManageModels => !IsHarnessMode && CanSendPrompt;
    public bool CanSwitchSession => !IsHarnessMode || !IsGenerating;
    public bool IsHarnessMode => _chatProvider is HarnessChatProvider;
    [ObservableProperty]
    private string _harnessStatus = string.Empty;

    public ObservableCollection<ChatSessionViewModel> Sessions { get; } = new();

    [ObservableProperty]
    private ChatSessionViewModel? _selectedSession;

    public async Task<bool> TryAddPendingImage(string sourcePathOrBytes, byte[]? bytes = null)
    {
        if (IsHarnessMode) return false;
        var modelName = string.IsNullOrWhiteSpace(SelectedSession?.Subtitle) ? "gemma4:e4b" : SelectedSession.Subtitle;
        
        bool isOnline = false;
        try
        {
            using var response = await _httpClient.GetAsync("http://localhost:11434/");
            isOnline = response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch
        {
            isOnline = false;
        }

        if (!isOnline)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsOllamaOnline = false;
            });
            await StartOllamaConnectionCheck();
        }

        await CheckModelVisionCapability(modelName);

        if (!IsModelVisionCompatible)
        {
            ShowVisionWarning();
            return false;
        }

        AddPendingImage(sourcePathOrBytes, bytes);
        return true;
    }

    partial void OnSelectedSessionChanged(ChatSessionViewModel? oldValue, ChatSessionViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.PropertyChanged -= SelectedSession_PropertyChanged;
        }
        if (newValue != null)
        {
            newValue.PropertyChanged += SelectedSession_PropertyChanged;
        }
        else
        {
            IsModelVisionCompatible = true;
        }
        OnPropertyChanged(nameof(GemmaSorPlaceholder));
        OnPropertyChanged(nameof(GemmaYanitHazirliyor));
    }

    private void SelectedSession_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatSessionViewModel.Subtitle))
        {
            OnPropertyChanged(nameof(GemmaSorPlaceholder));
            OnPropertyChanged(nameof(GemmaYanitHazirliyor));
        }
    }

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isGenerating;

    private int _sessionCounter = 1;

    private readonly string _storagePath;
    private readonly string _imagesPath;
    private readonly System.Threading.SemaphoreSlim _saveGate = new(1, 1);

    public string AddPendingImage(string sourcePathOrBytes, byte[]? bytes = null)
    {
        try
        {
            if (!Directory.Exists(_imagesPath))
            {
                Directory.CreateDirectory(_imagesPath);
            }
            string extension = ".png";
            if (bytes == null)
            {
                extension = Path.GetExtension(sourcePathOrBytes);
                if (string.IsNullOrEmpty(extension)) extension = ".png";
            }
            string destPath = Path.Combine(_imagesPath, $"{Guid.NewGuid()}{extension}");
            if (bytes != null)
            {
                File.WriteAllBytes(destPath, bytes);
            }
            else
            {
                File.Copy(sourcePathOrBytes, destPath, true);
            }
            PendingImagePaths.Add(destPath);
            return destPath;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Görsel ekleme hatası: {ex.Message}");
            return string.Empty;
        }
    }

    public async Task CheckModelVisionCapability(string modelName)
    {
        if (string.IsNullOrEmpty(modelName))
        {
            IsModelVisionCompatible = false;
            return;
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string payload = $"{{\"name\":\"{modelName}\"}}";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("http://localhost:11434/api/show", content);
            
            if (response.IsSuccessStatusCode)
            {
                string json = await response.Content.ReadAsStringAsync();
                var showResponse = JsonSerializer.Deserialize(json, OllamaJsonContext.Default.OllamaShowResponse);
                
                bool hasVision = false;
                if (showResponse?.Capabilities != null)
                {
                    foreach (var cap in showResponse.Capabilities)
                    {
                        if (cap.Equals("vision", StringComparison.OrdinalIgnoreCase))
                        {
                            hasVision = true;
                            break;
                        }
                    }
                }

                if (!hasVision && showResponse?.Details?.Families != null)
                {
                    foreach (var fam in showResponse.Details.Families)
                    {
                        if (fam.Equals("clip", StringComparison.OrdinalIgnoreCase))
                        {
                            hasVision = true;
                            break;
                        }
                    }
                }
                
                IsModelVisionCompatible = hasVision;
                return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Vision kontrol hatası: {ex.Message}");
        }

        IsModelVisionCompatible = false;
    }

    private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };

    private Task? _connectionCheckTask = null;

    private async Task StartOllamaConnectionCheck()
    {
        if (_connectionCheckTask == null)
        {
            _connectionCheckTask = RunConnectionCheckLoop();
        }
        await _connectionCheckTask;
    }

    private async Task RunConnectionCheckLoop()
    {
        try
        {
            while (true)
            {
                bool isOnline = false;
                try
                {
                    using var response = await _httpClient.GetAsync("http://localhost:11434/");
                    isOnline = response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.OK;
                }
                catch
                {
                    isOnline = false;
                }

                // Update on UI thread
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    IsOllamaOnline = isOnline;
                });

                if (isOnline) break;

                await Task.Delay(1500);
            }

            // Connection is established. Load models and verify if we need to open the model manager.
            await LoadLocalModelsAsync();

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (LocalModels.Count == 0)
                {
                    IsModelManagerOpen = true;
                    SelectedModelTab = 1; // Direct to download tab
                }
            });

            // Silently update capability checking.
            var modelName = string.IsNullOrWhiteSpace(SelectedSession?.Subtitle) ? "gemma4:e4b" : SelectedSession.Subtitle;
            await CheckModelVisionCapability(modelName);
        }
        finally
        {
            _connectionCheckTask = null;
        }
    }


    private static readonly HttpClient ChatHttpClient = new();
    private readonly IChatProvider _chatProvider;

    private static IChatProvider CreateProvider()
    {
        var config = HarnessConfiguration.FromEnvironment();
        return config is null ? new OllamaChatProvider(ChatHttpClient) : new HarnessChatProvider(config);
    }

    public MainWindowViewModel() : this(CreateProvider()) { }

    public void Dispose()
    {
        if (_chatProvider is IDisposable disposable) disposable.Dispose();
    }

    public MainWindowViewModel(IChatProvider chatProvider, string? storageRoot = null)
    {
        _chatProvider = chatProvider ?? throw new ArgumentNullException(nameof(chatProvider));
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IronPrompt");
        if (_chatProvider is HarnessChatProvider harness)
        {
            var config = harness.Configuration;
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IronPrompt.Harness", config.StorageKey);
            HarnessStatus = $"Local Harness · Principal {config.Principal} · Research {config.Research} · Extract {config.Extract} · {config.Capture} · preflight on first send";
        }
        root = storageRoot is null ? root : Path.GetFullPath(storageRoot);
        _storagePath = Path.Combine(root, "Sessions");
        _imagesPath = Path.Combine(root, "Images");
        _selectedSession = new ChatSessionViewModel
        {
            Id = "loading",
            Title = _currentLanguage == "tr" ? "Yükleniyor..." : "Loading...",
            Subtitle = (_chatProvider as HarnessChatProvider)?.Configuration.Principal ?? "gemma4:e4b"
        };
        // Run heavy I/O and network initialization tasks on a background thread to keep UI startup instant
        _ = Task.Run(async () => await LoadSessionsAsync());
        if (!IsHarnessMode) _ = Task.Run(async () => await StartOllamaConnectionCheck());
    }


    private async Task LoadSessionsAsync()
    {
        try
        {
            if (!Directory.Exists(_storagePath))
            {
                Directory.CreateDirectory(_storagePath);
            }

            var files = Directory.GetFiles(_storagePath, "*.json");
            var fileInfos = new System.Collections.Generic.List<FileInfo>();
            foreach (var f in files)
            {
                fileInfos.Add(new FileInfo(f));
            }
            fileInfos.Sort((x, y) => x.LastWriteTime.CompareTo(y.LastWriteTime));

            var loadedSessions = new System.Collections.Generic.List<ChatSessionViewModel>();

            foreach (var fileInfo in fileInfos)
            {
                try
                {
                    var json = await File.ReadAllTextAsync(fileInfo.FullName);
                    var data = JsonSerializer.Deserialize(json, OllamaJsonContext.Default.ChatSessionData);
                    if (data != null)
                    {
                        var vm = CreateSessionViewModel(data);
                        loadedSessions.Add(vm);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Oturum yükleme hatası ({fileInfo.Name}): {ex.Message}");
                }
            }

            // Cleanup orphaned image files
            _ = Task.Run(() =>
            {
                try
                {
                    if (Directory.Exists(_imagesPath))
                    {
                        var referencedImages = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var session in loadedSessions)
                        {
                            foreach (var msg in session.Messages)
                            {
                                foreach (var imgPath in msg.ImagePaths)
                                {
                                    referencedImages.Add(imgPath);
                                }
                            }
                        }

                        var imageFiles = Directory.GetFiles(_imagesPath);
                        foreach (var file in imageFiles)
                        {
                            if (!referencedImages.Contains(file))
                            {
                                try
                                {
                                    File.Delete(file);
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"Orphaned file deletion failed: {ex.Message}");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Orphaned images cleanup error: {ex.Message}");
                }
            });

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                Sessions.Clear();
                foreach (var session in loadedSessions)
                {
                    Sessions.Add(session);
                }

                if (Sessions.Count > 0)
                {
                    SelectedSession = Sessions[Sessions.Count - 1];
                }
                else
                {
                    CreateNewSession();
                }
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Oturum yükleme genel hatası: {ex.Message}");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Sessions.Count == 0)
                {
                    CreateNewSession();
                }
            });
        }
    }

    private ChatSessionViewModel CreateSessionViewModel(ChatSessionData data)
    {
        var vm = new ChatSessionViewModel
        {
            Id = data.Id,
            Title = data.Title,
            Subtitle = data.Subtitle,
            ScrollOffset = data.ScrollOffset
        };

        foreach (var msg in data.Messages)
        {
            var msgVm = new ChatMessageViewModel
            {
                SenderName = msg.SenderName,
                IsUser = msg.IsUser,
                IsWaiting = false,
                InterpretThinkingTags = !IsHarnessMode,
                ExecutionSummary = msg.ExecutionSummary
            };
            msgVm.SetRawContent(msg.RawContent);
            if (msg.ImagePaths != null)
            {
                foreach (var path in msg.ImagePaths)
                {
                    msgVm.ImagePaths.Add(path);
                }
            }
            vm.Messages.Add(msgVm);
        }

        vm.Initialize(async s => await SaveSessionAsync(s));
        return vm;
    }

    public async Task SaveSessionAsync(ChatSessionViewModel session)
    {
        await _saveGate.WaitAsync();
        try
        {
            var data = session.ToData();
            var filePath = Path.Combine(_storagePath, $"{session.Id}.json");
            var json = JsonSerializer.Serialize(data, OllamaJsonContext.Default.ChatSessionData);
            var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, json);
                File.Move(temporary, filePath, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Oturum kaydetme hatası: {ex.Message}");
            if (IsHarnessMode) HarnessStatus = "Conversation save failed; do not assume persistence.";
        }
        finally { _saveGate.Release(); }
    }

    [RelayCommand]
    private void CreateNewSession()
    {
        if (IsHarnessMode && IsGenerating) return;
        string defaultTitle = CurrentLanguage == "tr" ? "Yeni Sohbet" : "New Chat";
        
        // Find default model dynamically based on installed local models
        string defaultModel = (_chatProvider as HarnessChatProvider)?.Configuration.Principal ?? "gemma4:e4b";
        if (LocalModels.Count > 0)
        {
            bool activeModelInstalled = false;
            if (SelectedSession != null)
            {
                foreach (var model in LocalModels)
                {
                    if (model.Name.Equals(SelectedSession.Subtitle, StringComparison.OrdinalIgnoreCase))
                    {
                        activeModelInstalled = true;
                        break;
                    }
                }
            }

            if (activeModelInstalled && SelectedSession != null)
            {
                defaultModel = SelectedSession.Subtitle;
            }
            else
            {
                defaultModel = LocalModels[0].Name;
            }
        }

        var newSession = new ChatSessionViewModel
        {
            Id = Guid.NewGuid().ToString(),
            Title = $"{defaultTitle} {_sessionCounter++}",
            Subtitle = defaultModel
        };
        newSession.Initialize(async s => await SaveSessionAsync(s));

        Sessions.Add(newSession);
        SelectedSession = newSession;

        _ = SaveSessionAsync(newSession);
        
        // Immediately open the model manager so the user can verify/select their model choice
        if (!IsHarnessMode) _ = OpenModelManager();
    }

    [RelayCommand]
    private async Task SendMessage()
    {
        if (!IsHarnessMode) await StartOllamaConnectionCheck();
        if (string.IsNullOrWhiteSpace(InputText) || SelectedSession == null || SelectedSession.Id == "loading" || IsGenerating || !IsOllamaOnline) return;

        var session = SelectedSession;
        var modelName = string.IsNullOrWhiteSpace(session.Subtitle) ? "gemma4:e4b" : session.Subtitle;

        // Verify model exists before sending prompt to avoid 404 rejections
        bool modelExists = IsHarnessMode || await VerifyModelExistsAsync(modelName);
        if (!modelExists)
        {
            var warningText = GecersizModelWarning;
            var warningMessage = new ChatMessageViewModel 
            { 
                SenderName = modelName, 
                IsUser = false, 
                IsWaiting = false 
            };
            warningMessage.AppendAndParse(warningText);
            session.Messages.Add(warningMessage);

            _ = OpenModelManager();
            return;
        }

        if (PendingImagePaths.Count > 0)

        {
            await CheckModelVisionCapability(modelName);
            if (!IsModelVisionCompatible)
            {
                ShowVisionWarning();
                return;
            }
        }

        var prompt = InputText;
        InputText = string.Empty;

        var senderName = CurrentLanguage == "tr" ? "Sen" : "You";
        var userMessage = new ChatMessageViewModel { SenderName = senderName, IsUser = true, IsWaiting = false,
            IsPendingTurn = IsHarnessMode, InterpretThinkingTags = !IsHarnessMode };
        userMessage.AppendAndParse(prompt);
        foreach (var imgPath in PendingImagePaths)
        {
            userMessage.ImagePaths.Add(imgPath);
        }
        session.Messages.Add(userMessage);
        PendingImagePaths.Clear();

        var gemmaMessage = new ChatMessageViewModel { SenderName = modelName, IsUser = false, IsWaiting = true,
            IsPendingTurn = IsHarnessMode, InterpretThinkingTags = !IsHarnessMode };
        session.Messages.Add(gemmaMessage);

        try
        {
            IsGenerating = true;
            if (IsHarnessMode) HarnessStatus = "Harness executing locally (final response on completion)...";
            var messages = new List<ChatInputMessage>();
            foreach (var msg in session.Messages)
            {
                if (msg == gemmaMessage) continue;
                messages.Add(new ChatInputMessage(msg.IsUser ? "user" : "assistant",
                    msg.GetRawContent(), msg.HasThinking ? msg.ThinkingText : "",
                    new List<string>(msg.ImagePaths)));
            }

            var request = new ChatRequest(session.Id, modelName, messages);
            await foreach (var update in _chatProvider.StreamAsync(request))
            {
                if (!string.IsNullOrEmpty(update.Thinking))
                    gemmaMessage.AppendAndParse("", update.Thinking);
                if (!string.IsNullOrEmpty(update.Content) || update.Done)
                    gemmaMessage.AppendAndParse(update.Content);
                if (update.ExecutionSummary is not null) gemmaMessage.ExecutionSummary = update.ExecutionSummary;
            }

            if ((session.Title.StartsWith("Yeni Sohbet") || session.Title.StartsWith("New Chat")) && prompt.Length > 15)
            {
                session.Title = prompt.Substring(0, 15) + "...";
            }

            userMessage.IsPendingTurn = gemmaMessage.IsPendingTurn = false;
            if (IsHarnessMode) HarnessStatus = "Harness turn completed. Execution details attached to the response.";
            await SaveSessionAsync(session);
        }
        catch (Exception ex)
        {
            if (_chatProvider is HarnessChatProvider harness)
            {
                session.Messages.Remove(gemmaMessage);
                session.Messages.Remove(userMessage);
                if (SelectedSession == session) InputText = prompt;
                HarnessStatus = ex.Message;
                if (harness.Faulted) IsOllamaOnline = false;
                return;
            }
            string errPrefix = CurrentLanguage == "tr" ? "Hata" : "Error";
            gemmaMessage.AppendAndParse($"{errPrefix}: {ex.Message}");
        }
        finally
        {
            IsGenerating = false;
        }
    }

    [RelayCommand]
    private void DeleteSession(ChatSessionViewModel session)
    {
        if (session == null || (IsHarnessMode && IsGenerating)) return;

        if (SelectedSession == session)
        {
            SelectedSession = null;
        }

        Sessions.Remove(session);

        _ = Task.Run(() =>
        {
            try
            {
                foreach (var msg in session.Messages)
                {
                    foreach (var path in msg.ImagePaths)
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                    }
                }

                var filePath = Path.Combine(_storagePath, $"{session.Id}.json");
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Oturum silme hatası: {ex.Message}");
            }
        });

        if (Sessions.Count == 0)
        {
            CreateNewSession();
        }
    }

    [RelayCommand]
    private async Task OpenModelManager()
    {
        if (IsHarnessMode) return;
        IsModelManagerOpen = true;
        HasDownloadError = false;
        DownloadStatus = string.Empty;
        await LoadLocalModelsAsync();
        
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            SelectedModelTab = LocalModels.Count > 0 ? 0 : 1;
        });
    }

    [RelayCommand]
    private void ShowDeleteConfirmation(string modelName)
    {
        DeleteModelName = modelName;
        IsDeleteConfirmationOpen = true;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        IsDeleteConfirmationOpen = false;
        DeleteModelName = string.Empty;
    }

    [RelayCommand]
    private async Task ConfirmDelete()
    {
        if (string.IsNullOrWhiteSpace(DeleteModelName)) return;

        var modelToDelete = DeleteModelName;
        IsDeleteConfirmationOpen = false;
        DeleteModelName = string.Empty;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var requestData = new OllamaDeleteRequest { Name = modelToDelete };
            
            using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost:11434/api/delete")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(requestData, OllamaJsonContext.Default.OllamaDeleteRequest),
                    Encoding.UTF8,
                    "application/json"
                )
            };

            using var response = await client.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                await LoadLocalModelsAsync();

                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (SelectedSession != null && SelectedSession.Subtitle.Equals(modelToDelete, StringComparison.OrdinalIgnoreCase))
                    {
                        if (LocalModels.Count > 0)
                        {
                            SelectedSession.Subtitle = LocalModels[0].Name;
                        }
                        else
                        {
                            SelectedSession.Subtitle = "gemma4:e4b";
                        }
                        _ = SaveSessionAsync(SelectedSession);
                        _ = CheckModelVisionCapability(SelectedSession.Subtitle);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error deleting model: {ex.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanCloseModelManager))]
    private void CloseModelManager()
    {
        IsModelManagerOpen = false;
    }

    private bool CanCloseModelManager() => !IsDownloadingModel;

    [RelayCommand]
    private void SelectModel(string modelName)
    {
        if (SelectedSession != null)
        {
            SelectedSession.Subtitle = modelName;
            _ = SaveSessionAsync(SelectedSession);
            _ = CheckModelVisionCapability(modelName);
        }
        IsModelManagerOpen = false;
    }

    [RelayCommand]
    private void OpenOllamaLibrary()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://ollama.com/library",
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error opening library URL: {ex.Message}");
        }
    }

    public async Task LoadLocalModelsAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync("http://localhost:11434/api/tags");
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync();
                var listResponse = JsonSerializer.Deserialize(json, OllamaJsonContext.Default.OllamaListResponse);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LocalModels.Clear();
                    if (listResponse?.Models != null)
                    {
                        foreach (var model in listResponse.Models)
                        {
                            LocalModels.Add(model);
                        }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading local models: {ex.Message}");
        }
    }

    private async Task<bool> VerifyModelExistsAsync(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return false;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            string payload = $"{{\"name\":\"{modelName}\"}}";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("http://localhost:11434/api/show", content);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    [RelayCommand]
    private async Task PullModel(string? parameter)
    {
        string target = string.IsNullOrWhiteSpace(parameter) ? DownloadModelName : parameter;
        if (string.IsNullOrWhiteSpace(target) || IsDownloadingModel) return;

        var modelToPull = target.Trim();
        IsDownloadingModel = true;
        HasDownloadError = false;
        DownloadProgress = 0;
        DownloadProgressPercentage = "0%";
        DownloadStatus = CurrentLanguage == "tr" ? "İndirme başlatılıyor..." : "Starting download...";

        try
        {
            using var client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            var requestData = new OllamaPullRequest { Name = modelToPull, Stream = true };
            var jsonContent = new StringContent(
                JsonSerializer.Serialize(requestData, OllamaJsonContext.Default.OllamaPullRequest),
                Encoding.UTF8,
                "application/json"
            );

            using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/api/pull") { Content = jsonContent };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream);

            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                var chunk = JsonSerializer.Deserialize(line, OllamaJsonContext.Default.OllamaPullResponse);
                if (chunk != null)
                {
                    if (!string.IsNullOrEmpty(chunk.Error))
                    {
                        throw new Exception(chunk.Error);
                    }

                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!string.IsNullOrEmpty(chunk.Status))
                        {
                            DownloadStatus = chunk.Status;
                        }

                        if (chunk.Total.HasValue && chunk.Completed.HasValue && chunk.Total.Value > 0)
                        {
                            double percentage = (double)chunk.Completed.Value / chunk.Total.Value * 100;
                            DownloadProgress = percentage;
                            
                            double completedGB = (double)chunk.Completed.Value / (1024 * 1024 * 1024);
                            double totalGB = (double)chunk.Total.Value / (1024 * 1024 * 1024);
                            DownloadProgressPercentage = $"{percentage:F1}% ({completedGB:F2} / {totalGB:F2} GB)";
                        }
                    });
                }
            }

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                DownloadProgress = 100;
                DownloadProgressPercentage = "100%";
                DownloadStatus = CurrentLanguage == "tr" ? "Başarıyla indirildi!" : "Successfully pulled!";
            });

            await LoadLocalModelsAsync();
            
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (SelectedSession != null)
                {
                    SelectedSession.Subtitle = modelToPull;
                    _ = SaveSessionAsync(SelectedSession);
                    _ = CheckModelVisionCapability(modelToPull);
                }
                DownloadModelName = string.Empty;
            });
        }
        catch (Exception ex)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                HasDownloadError = true;
                string errMsg = ex.Message;
                if (errMsg.Contains("file does not exist", StringComparison.OrdinalIgnoreCase) ||
                    errMsg.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                    errMsg.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
                {
                    errMsg = CurrentLanguage == "tr"
                        ? "Model bulunamadı! Lütfen model ismini kontrol edin."
                        : "Model not found! Please check the model name.";
                }
                DownloadStatus = (CurrentLanguage == "tr" ? "Hata: " : "Error: ") + errMsg;
            });
        }
        finally
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsDownloadingModel = false;
            });
        }
    }
}
