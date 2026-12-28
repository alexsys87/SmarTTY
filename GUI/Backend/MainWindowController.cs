using SmarTTY.Transport;
using SmarTTY.Ssh;
using SmarTTY.CodeEditing;
using SmarTTY.Completion;
using SmarTTY.Controls;
using SmarTTY.GUI.Styles;
using SmarTTY.GUI.Mcp;
using SmarTTY.IO;
using SmarTTY.Mcp;
using SmarTTY.Terminal;
using SmarTTY.GUI.TerminalView;
using SmarTTY.Terminal.Input;
using SmarTTY.TextEditing;
using SmarTTY.Utilities;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using VisualTTY;
using VisualTTY.DeviceTerminal;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Separator = System.Windows.Controls.Separator;

namespace SmarTTY.GUI.Backend;

public class MainWindowController : INotifyPropertyChanged
{
    public class MenuCommandHandlersImpl : INotifyPropertyChanged
    {
        private MainWindowController _Controller;

        private bool _LogInProgress;

        private FileExplorer _FileListExplorer;

        public bool AutoCloseTabs
        {
            get
            {
                return _Controller.Settings.AutoCloseTabs;
            }
            set
            {
                _Controller.Settings.AutoCloseTabs = value;
                _Controller.Settings.Save();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("AutoCloseTabs"));
            }
        }

        public bool AutoWrapLines
        {
            get
            {
                return _Controller.Settings.AutoWrapLines;
            }
            set
            {
                _Controller.Settings.AutoWrapLines = value;
                _Controller.Settings.Save();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("AutoWrapLines"));
                foreach (SessionWrapper allSession in _Controller.AllSessions)
                {
                    foreach (NormalTabContext item in allSession.Tabs.OfType<NormalTabContext>())
                    {
                        if (item.Terminal != null)
                        {
                            item.Terminal.AutoWrap = value;
                        }
                    }
                }
            }
        }

        public bool MinimalisticMode
        {
            get
            {
                return _Controller.MinimalisticMode;
            }
            set
            {
                _Controller.MinimalisticMode = value;
                if (value && _Controller.Settings.ShowMinimalisticModeWarning)
                {
                    MinimalisticModeWindow minimalisticModeWindow = new MinimalisticModeWindow();
                    WindowOwnership.Attach(minimalisticModeWindow, _Controller._Window);
                    minimalisticModeWindow.ShowDialog();
                    _Controller.Settings.ShowMinimalisticModeWarning = !minimalisticModeWindow.DontShowAgain;
                    _Controller.Settings.Save();
                }
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("MinimalisticMode"));
            }
        }

        public bool FullScreenMode
        {
            get
            {
                return _Controller.FullScreenMode;
            }
            set
            {
                _Controller.FullScreenMode = value;
            }
        }

        public bool FileListVisible
        {
            get
            {
                return _Controller.ActiveSession?.ActiveTab?.FileExplorer?.IsVisible
                    ?? _Controller.Settings.VirtualTerminal.ShowFileExplorer;
            }
            set
            {
                VirtualTerminalSettings virtualTerminalSettings = _Controller.Settings.VirtualTerminal;
                if (virtualTerminalSettings.ShowFileExplorer != value)
                {
                    virtualTerminalSettings.ShowFileExplorer = value;
                    _Controller.Settings.Save();
                }
                foreach (SessionWrapper allSession in _Controller.AllSessions)
                {
                    foreach (ITabContext tab in allSession.Tabs)
                    {
                        FileExplorer fileExplorer = tab.FileExplorer;
                        if (fileExplorer != null && fileExplorer.IsVisible != value)
                        {
                            fileExplorer.IsVisible = value;
                        }
                    }
                }
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("FileListVisible"));
            }
        }

        internal void OnActiveTabChanged(ITabContext activeTab)
        {
            FileExplorer fileExplorer = activeTab?.FileExplorer;
            if (_FileListExplorer != fileExplorer)
            {
                if (_FileListExplorer != null)
                {
                    _FileListExplorer.PropertyChanged -= FileListExplorer_PropertyChanged;
                }
                _FileListExplorer = fileExplorer;
                if (_FileListExplorer != null)
                {
                    _FileListExplorer.PropertyChanged += FileListExplorer_PropertyChanged;
                }
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("FileListVisible"));
        }

        private void FileListExplorer_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == "IsVisible")
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("FileListVisible"));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public MenuCommandHandlersImpl(MainWindowController mainWindowController)
        {
            _Controller = mainWindowController;
        }

        /// <summary>Returns the active SSH session, or throws a readable error when a COM/TCP tab (or nothing) is active.</summary>
        private SessionWrapper RequireSshSession(string feature)
        {
            SessionWrapper activeSession = _Controller.ActiveSession;
            if (activeSession == null || activeSession.IsPlaceholder)
            {
                throw new Exception("No session active");
            }
            if (activeSession.IsDevice)
            {
                throw new Exception(feature + " is available only in SSH sessions.");
            }
            return activeSession;
        }

        internal void SaveFile()
        {
            try
            {
                // In the background: a slow connection must not freeze the window. Closing a tab or the
                // window still saves synchronously (TrySave).
                ((_Controller.ActiveSession?.ActiveTab as EditorTabContext) ?? throw new Exception("No active editor tab")).Editor.SaveInBackground();
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void NewSession()
        {
            ConnectionSelectionWindow connectionSelectionWindow = new ConnectionSelectionWindow(showRawConnections: true, null);
            // Owned by the main window: a window that is modal to it but does not belong to it can be left behind it.
            WindowOwnership.Attach(connectionSelectionWindow, _Controller._Window);
            bool? dialogResult = connectionSelectionWindow.ShowDialog();
            DeviceTerminalSettings pendingDevice = connectionSelectionWindow.Controller.TakePendingRawConnectionSettings();
            if (pendingDevice != null)
            {
                _Controller.AddDeviceSession(pendingDevice);
            }
            else if (dialogResult == true && connectionSelectionWindow.Controller.CreatedSession != null)
            {
                _Controller.AddSession(connectionSelectionWindow.Controller.CreatedSession, connectionSelectionWindow.Controller.SelectedSettings, createFirstPage: true);
            }
        }

        internal void CloseTab()
        {
            _Controller.CloseActivePage();
        }

        internal void ReplayLog()
        {
            try
            {
                ITabContext activeTab = _Controller.ActiveSession?.ActiveTab;
                string chosen = LocalFileDialogWindow.OpenFile(_Controller._Window, "Play back a recorded log of received data",
                    "All files (*.*)|*.*|Text log (*.log)|*.log|Hex dump (*.txt)|*.txt|Raw bytes (*.bin)|*.bin");
                if (chosen == null)
                {
                    return;
                }
                byte[] bytes;
                using (FileStream fileStream = File.OpenRead(chosen))
                {
                    using (MemoryStream memoryStream = new MemoryStream())
                    {
                        fileStream.CopyTo(memoryStream);
                        bytes = memoryStream.ToArray();
                    }
                }
                // Device terminals record raw bytes, SSH terminals record UTF-8 text.
                if (activeTab is DeviceTabContext deviceTab)
                {
                    LogReplayWindow.Replay(bytes, deviceTab.Terminal);
                    return;
                }
                ITerminalSurface terminalEmulatorControl = (activeTab as NormalTabContext)?.Terminal;
                if (terminalEmulatorControl == null)
                {
                    throw new Exception("No active terminal");
                }
                LogReplayWindow.Replay(Encoding.UTF8.GetString(bytes), terminalEmulatorControl);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void MakeLog()
        {
            try
            {
                ITerminalSurface terminalEmulatorControl = (_Controller.ActiveSession?.ActiveTab as NormalTabContext)?.Terminal;
                if (terminalEmulatorControl == null)
                {
                    throw new Exception("No active terminal");
                }
                if (_LogInProgress)
                {
                    terminalEmulatorControl.OpenLogFile(null);
                }
                else
                {
                    string logFile = LocalFileDialogWindow.SaveFile(_Controller._Window, "Save the terminal log to a file",
                        "Text log (*.log)|*.log|All files (*.*)|*.*");
                    if (logFile == null)
                    {
                        return;
                    }
                    terminalEmulatorControl.OpenLogFile(logFile);
                }
                _LogInProgress = !_LogInProgress;
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void OpenFile(ITabContext tabWithCurrentDir = null)
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("Opening remote files");
                tabWithCurrentDir = tabWithCurrentDir ?? activeSession.ActiveTab;
                RemoteOpenFileWindow remoteOpenFileWindow = activeSession.CreateRemoteOpenFileDialog();
                // A name that does not exist yet opens an empty editor that creates the file on save.
                remoteOpenFileWindow.AllowNewFile = true;
                string text = activeSession.TryExtractCurrentDir(tabWithCurrentDir) ?? activeSession.LastDownloadDir;
                if ((tabWithCurrentDir as NormalTabContext)?.Terminal is WpfSmartTerminal sshTerminalControl)
                {
                    remoteOpenFileWindow.InitialDirectory = sshTerminalControl.CurrentDirectory;
                }
                else if (text == activeSession.CurrentDirDuringLastOpen && !string.IsNullOrEmpty(activeSession.LastUsedOpenDir))
                {
                    remoteOpenFileWindow.InitialDirectory = activeSession.LastUsedOpenDir;
                }
                else
                {
                    remoteOpenFileWindow.InitialDirectory = text;
                }
                string selectedPath = remoteOpenFileWindow.PickPath();
                if (selectedPath != null)
                {
                    activeSession.LastUsedOpenDir = RemotePathUtils.GetDirectoryName(selectedPath);
                    activeSession.CurrentDirDuringLastOpen = text;
                    CreateNewEditorTab(activeSession, selectedPath);
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <param name="columnUnit">What the column of <paramref name="initialLoc"/> counts (a compiler message says it in screen columns or bytes).</param>
        public void CreateNewEditorTab(SessionWrapper session, string fn, TextDocument.TextPosition initialLoc = default(TextDocument.TextPosition), ColumnUnit columnUnit = ColumnUnit.Characters)
        {
            if (session.IsWindowsHost)
            {
                // "C:\Users\me\a.txt" and "/c:/Users/me/a.txt" are one file, and SFTP wants the second form.
                fn = SmarTTY.Ssh.WindowsSftpPath.Normalize(fn);
            }
            EditorTabContext editorTabContext = session.TryActivateEditorForFile(fn);
            if (editorTabContext != null)
            {
                try
                {
                    editorTabContext.Editor.SetCaretFromColumnUnit(initialLoc, columnUnit);
                    return;
                }
                catch
                {
                    return;
                }
            }
            // The text view and the hex view are the WPF ones (stages 3B-3 and 3E-4): the tab shows one of them.
            TextView.WpfTextEditor view = new TextView.WpfTextEditor();
            RemoteFileEditor editor = new RemoteFileEditor(session, fn, _Controller.Settings, initialLoc, MessageBoxes.Exception, columnUnit, new HexView.WpfHexEditor(), view);
            view.PreviewKeyDown += (object sender, System.Windows.Input.KeyEventArgs e) => Editor_PreviewKeyDown(editor, e);
            view.KeyUp += (object sender, System.Windows.Input.KeyEventArgs e) =>
            {
                if (e.Key == System.Windows.Input.Key.LeftCtrl || e.Key == System.Windows.Input.Key.RightCtrl)
                {
                    _Controller.ActiveSession?.OnCtrlReleased();
                }
            };
            view.MouseMove += _Controller.WpfEditor_MouseMove;
            view.ModifiedChanged += (object sender, EventArgs e) => UpdateEditorTitle(editor);
            editor.LoadFailed += (object sender, EventArgs e) =>
            {
                session.CloseFirstMatchingPage((ITabContext tabContext) => (tabContext as EditorTabContext)?.Editor == editor, closeSessionIfEmpty: false);
            };
            editor.SavingChanged += (object sender, EventArgs e) => UpdateEditorTitle(editor);
            editor.SyntaxChoiceChanged += (object sender, EventArgs e) => _Controller.ApplySyntaxHighlighting(editor);
            editor.LoadCompleted += (object sender, EventArgs e) =>
            {
                UpdateEditorTitle(editor);
                // A file whose name tells nothing (e.g. a script without an extension) may still be
                // recognized by its "#!" line now that the content is known. The completion language follows
                // the detection even when the highlighting is off, so this runs in that case too.
                if (editor.SyntaxOverride == null && SyntaxHighlighting.DetectLanguage(editor.RemotePath) == SyntaxHighlighting.Language.Plain)
                {
                    _Controller.ApplySyntaxHighlighting(editor);
                }
            };
            _Controller.ApplyEditorSettings(editor);
            view.ZoomChanged += (object sender, EventArgs e) => _Controller.ApplyEditorZoom(view.FontZoom);
            EditorTabContext newTab = session.AddNewFileEditorOrThrow(editor, fn);
            editor.Tag = newTab;
            // A Markdown file shows its preview as it was switched last.
            newTab.Commands.MarkdownPreviewOn = !_Controller.Settings.Editor.HideMarkdownPreview;
            newTab.Commands.MarkdownPreviewChanged += (object sender, EventArgs e) =>
            {
                _Controller.Settings.Editor.HideMarkdownPreview = !newTab.Commands.MarkdownPreviewOn;
                _Controller.Settings.Save();
            };
            newTab.FileLinkClicked += (path, anchor) => OpenLinkedFile(session, path, anchor);
            // The tool bar and the context menu of the editor.
            newTab.Commands.SaveRequested += (object sender, EventArgs e) => SaveFile();
            newTab.Commands.GoToLineRequested += (object sender, EventArgs e) => GoToLine(editor);
            newTab.Commands.ShowChangesRequested += (object sender, EventArgs e) => ShowChanges(editor);
            newTab.Commands.RunRequested += (object sender, EventArgs e) => RunInTerminal(editor, session);
            newTab.Commands.FollowLogRequested += (object sender, EventArgs e) => FollowLog(editor.RemotePath);
            newTab.Commands.ShowAllCharactersChanged += (object sender, EventArgs e) =>
            {
                // The switch on the tool bar and in the context menu is the same setting as in the settings window.
                _Controller.Settings.Editor.ShowAllCharacters = view.ShowAllCharacters;
                _Controller.Settings.Save();
            };
            newTab.Commands.WordWrapChanged += (object sender, EventArgs e) =>
            {
                _Controller.Settings.Editor.WordWrap = view.WordWrap;
                _Controller.Settings.Save();
            };
            newTab.Commands.HexViewOptionsChanged += (object sender, EventArgs e) =>
            {
                // The next hex view opens with the byte order, the groups and the row width chosen last.
                IHexEditorView hex = editor.HexEditor;
                _Controller.Settings.Editor.HexBytesPerRow = hex.BytesPerRow;
                _Controller.Settings.Editor.HexGroupSize = hex.GroupSize;
                _Controller.Settings.Editor.HexBigEndian = hex.BigEndian;
                _Controller.Settings.Editor.HexColorByValue = hex.ColorByValue;
                _Controller.Settings.Editor.HexShowDataInspector = hex.ShowDataInspector;
                _Controller.Settings.Save();
            };
        }

        // A link of the Markdown preview to another file of the server: the file opens in an editor tab (or its tab comes forward), at the heading
        // of the anchor when it is Markdown too.
        private void OpenLinkedFile(SessionWrapper session, string path, string anchor)
        {
            if (path.EndsWith("/", StringComparison.Ordinal))
            {
                MessageBoxes.Info(path + " is a folder.");
                return;
            }
            try
            {
                string fn = session.IsWindowsHost ? SmarTTY.Ssh.WindowsSftpPath.Normalize(path) : path;
                CreateNewEditorTab(session, fn);
                session.TryActivateEditorForFile(fn)?.ShowMarkdownAnchor(anchor);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void Search()
        {
            ITabContext activeTab = _Controller.ActiveSession?.ActiveTab;
            if (activeTab is EditorTabContext editorTab && editorTab.Editor.IsHexMode)
            {
                editorTab.ShowHexFind();
                return;
            }
            TextSearcher searcher = activeTab?.Searcher;
            if (searcher != null)
            {
                searcher.IsReplaceVisible = false;
                searcher.Activate();
            }
        }

        private void GoToLine(RemoteFileEditor editor)
        {
            if (editor == null)
            {
                return;
            }
            if (editor.IsHexMode)
            {
                GoToOffsetWindow offsetWindow = new GoToOffsetWindow(editor.HexEditor.CaretOffset, editor.HexEditor.Length)
                {
                    Owner = _Controller._Window
                };
                if (offsetWindow.ShowDialog() == true)
                {
                    editor.HexEditor.GoToOffset(offsetWindow.Offset);
                }
                editor.FocusActiveView();
                return;
            }
            GoToLineWindow window = new GoToLineWindow(editor.TextView.CaretPosition.Line + 1, Math.Max(1, editor.TextView.LineCount))
            {
                Owner = _Controller._Window
            };
            if (window.ShowDialog() == true)
            {
                editor.TextView.GoToPosition(window.Line - 1, Math.Max(0, window.Column - 1));
            }
            editor.FocusActiveView();
        }

        /// <summary>
        /// Runs the file of the editor in the terminal (F5): from its folder, in the terminal tab used last (a new one when
        /// there is none). Unsaved changes, and a file that does not exist yet, are saved first after a question.
        /// </summary>
        private void RunInTerminal(RemoteFileEditor editor, SessionWrapper session)
        {
            if (editor == null || session == null || !editor.CanRunInTerminal || editor.IsSaving)
            {
                return;
            }
            if (!editor.IsModified && !editor.IsNewFile)
            {
                session.RunRemoteScript(editor.RemotePath, editor.RunInterpreter);
                return;
            }
            if (!MessageBoxes.Ask("Save " + RemotePathUtils.GetFileName(editor.RemotePath) + " and run it?"))
            {
                return;
            }
            if (!editor.CanSave)
            {
                // Still loading or reloading: the save would be ignored, and the script would wait for it for good.
                return;
            }
            // The save runs in the background: the file is run once it is on the server. When it ends without having saved
            // (a conflict, a refused write, a problem the check found) nothing is run; F5 starts again.
            EventHandler runWhenSaved = null;
            runWhenSaved = (object sender, EventArgs e) =>
            {
                if (editor.IsSaving)
                {
                    return;
                }
                editor.SavingChanged -= runWhenSaved;
                if (!editor.IsModified && !editor.IsNewFile)
                {
                    session.RunRemoteScript(editor.RemotePath, editor.RunInterpreter);
                }
            };
            editor.SavingChanged += runWhenSaved;
            editor.SaveInBackground();
        }

        /// <summary>Shows what has been changed in the editor against the file on the server (Show Changes).</summary>
        private void ShowChanges(RemoteFileEditor editor)
        {
            if (editor == null || editor.IsHexMode)
            {
                return;
            }
            ChangesWindow window = new ChangesWindow(RemotePathUtils.GetFileName(editor.RemotePath), editor.GetChanges())
            {
                Owner = _Controller._Window
            };
            window.ShowDialog();
            editor.FocusActiveView();
        }

        /// <summary>The tab title: the file name, "(new)" until the file exists, "(saving)" and "*" for unsaved changes.</summary>
        private static void UpdateEditorTitle(RemoteFileEditor editor)
        {
            if (editor?.Tag is EditorTabContext editorTabContext)
            {
                string title = RemotePathUtils.GetFileName(editorTabContext.FilePath);
                if (editor.IsNewFile)
                {
                    title += " (new)";
                }
                if (editor.IsPreview)
                {
                    title += " (preview, read-only)";
                }
                else if (editor.IsReadOnlyMode)
                {
                    title += " (read-only)";
                }
                if (editor.IsSaving)
                {
                    title += " (saving)";
                }
                if (editor.IsModified)
                {
                    title += " *";
                }
                editorTabContext.Title = title;
            }
        }

        // The keys of the window and of the session in the text view of a file tab: what the WinForms editor's KeyDown handler did, on WPF.
        private void Editor_PreviewKeyDown(RemoteFileEditor editor, System.Windows.Input.KeyEventArgs e)
        {
            System.Windows.Input.Key key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            System.Windows.Input.ModifierKeys modifiers = System.Windows.Input.Keyboard.Modifiers;
            bool control = (modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
            bool alt = (modifiers & System.Windows.Input.ModifierKeys.Alt) != 0;
            bool shift = (modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
            if (control && !alt && key == System.Windows.Input.Key.Tab)
            {
                _Controller.ActiveSession?.OnCtrlTabPressed(shift);
                e.Handled = true;
                return;
            }
            if (control && !alt && !shift)
            {
                switch (key)
                {
                    case System.Windows.Input.Key.S:
                        e.Handled = true;
                        SaveFile();
                        break;
                    case System.Windows.Input.Key.O:
                        e.Handled = true;
                        OpenFile();
                        break;
                    case System.Windows.Input.Key.W:
                        e.Handled = true;
                        CloseTab();
                        break;
                    case System.Windows.Input.Key.H:
                        // Ctrl+H is also Backspace as a character: keep it from reaching the editor.
                        e.Handled = true;
                        if (!editor.IsHexMode)
                        {
                            _Controller.ActiveSession?.ActiveTab?.Searcher?.ActivateReplace();
                        }
                        break;
                    case System.Windows.Input.Key.G:
                        e.Handled = true;
                        GoToLine(editor);
                        break;
                }
            }
            else if (control && shift && !alt && key == System.Windows.Input.Key.M)
            {
                if (editor.Tag is EditorTabContext markdownTab)
                {
                    e.Handled = markdownTab.TryToggleMarkdownPreview();
                }
            }
            else if (!control && !alt && !shift && key == System.Windows.Input.Key.F5)
            {
                if (editor.CanRunInTerminal && editor.Tag is EditorTabContext runnableTab)
                {
                    e.Handled = true;
                    runnableTab.Commands.RunCommand(EditorToolbarCommand.RunFile);
                }
            }
            else if (!control && !alt && key == System.Windows.Input.Key.F3)
            {
                if (editor.Tag is EditorTabContext editorTabContext)
                {
                    e.Handled = true;
                    editorTabContext.Searcher?.Search(shift);
                }
            }
        }

        internal void Copy()
        {
            ITabContext activeTab = _Controller.ActiveSession?.ActiveTab;
            if (activeTab is DeviceTabContext deviceTab)
            {
                deviceTab.Terminal.CopySelection();
                return;
            }
            if (activeTab is NormalTabContext normalTab)
            {
                normalTab.Terminal.CopySelection();
                return;
            }
            (activeTab as EditorTabContext)?.Editor.CopySelection();
        }

        internal void Paste()
        {
            ITabContext activeTab = _Controller.ActiveSession?.ActiveTab;
            if (activeTab is DeviceTabContext deviceTab)
            {
                deviceTab.Terminal.Paste();
                return;
            }
            if (activeTab is NormalTabContext normalTab)
            {
                normalTab.Terminal.Paste();
                return;
            }
            (activeTab as EditorTabContext)?.Editor.Paste();
        }

        internal void CopyAll()
        {
            _Controller.CopyAll();
        }

        internal void SCPTransfers()
        {
            if (_Controller.ActiveSession?.IsDevice == true)
            {
                return;
            }
            _Controller.ActiveSession?.SCPController?.Show();
        }

        internal void UploadFile()
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("File transfer");
                SCPUploadWindow scpUploadWindow = new SCPUploadWindow(activeSession.ExecuteAsyncCommand)
                {
                    RemoteDirectory = _Controller.Settings.DefaultUploadDirectory
                };
                WindowOwnership.Attach(scpUploadWindow, _Controller._Window);
                if (scpUploadWindow.ShowDialog() == true)
                {
                    _Controller.Settings.DefaultUploadDirectory = scpUploadWindow.RemoteDirectory.Trim();
                    string dir = _Controller.Settings.DefaultUploadDirectory;
                    activeSession.ExpandHomeDirIfNeeded(ref dir);
                    _Controller.Settings.DefaultUploadDirectory = dir;
                    _Controller.Settings.Save();
                    activeSession.UploadFilesToDirectory(scpUploadWindow.LocalFiles, _Controller.Settings.DefaultUploadDirectory);
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void Settings()
        {
            GlobalSettingsWindow globalSettingsWindow = new GlobalSettingsWindow(_Controller.Settings, _Controller.PreviewTerminalColors);
            globalSettingsWindow.Owner = (Window)_Controller._Window;
            if (globalSettingsWindow.ShowDialog() != true)
            {
                return;
            }
            _Controller.Settings.Save();
            foreach (SessionWrapper session in _Controller.AllSessions)
            {
                session.ApplyTransferSettings();
                session.SaveTransferQueue();
            }
            FontSpec font = _Controller.Settings.EffectiveFont;
            foreach (SessionWrapper allSession in _Controller.AllSessions)
            {
                foreach (ITabContext tab in allSession.Tabs)
                {
                    if (tab is NormalTabContext { Terminal: WpfTerminal wpfTerminal })
                    {
                        _Controller.ApplyTerminalSettings(wpfTerminal, font);
                    }
                    else if (tab is DeviceTabContext deviceTab)
                    {
                        deviceTab.ApplyCommonSettings();
                    }
                    else if (tab is EditorTabContext editorTabContext)
                    {
                        _Controller.ApplyEditorSettings(editorTabContext.Editor);
                    }
                }
            }
            _Controller.ApplyGlobalVisualSettings();
            _Controller.ApplyMcpSettings();
            if (_Controller.Settings.TerminalOpacityPercent < SmarTTY.Utilities.WindowChromeRules.MaxOpacityPercent
                && !TerminalBackdrop.IsSeeThroughWindow(_Controller._Window))
            {
                MessageBoxes.Info("The transparent terminal background takes effect the next time the main window is opened "
                    + "(restart SmarTTY, or use File > Back to launcher and connect again).");
            }
        }

        internal void SetupPublicKey()
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("Public key authentication");
                PublicKeyManagerWindow.Show(_Controller._Window, activeSession.Session, activeSession.Settings);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void About()
        {
            AboutWindow aboutWindow = new AboutWindow();
            WindowOwnership.Attach(aboutWindow, _Controller._Window);
            aboutWindow.ShowDialog();
        }

        internal void DownloadDir()
        {
            try
            {
                DirectoryTransferWindow window = new DirectoryTransferWindow(RequireSshSession("Directory transfer").Session, isUpload: false)
                {
                    LocalDirectory = _Controller.Settings.DefaultDownloadDirectory
                };
                window.Closed += Frm_FormClosed;
                WindowOwnership.Attach(window, _Controller._Window);
                window.Show();
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        private void Frm_FormClosed(object sender, EventArgs e)
        {
            DirectoryTransferWindow window = (DirectoryTransferWindow)sender;
            if (window.IsUpload)
            {
                _Controller.Settings.DefaultUploadDirectory = window.RemoteDirectory;
            }
            else
            {
                _Controller.Settings.DefaultDownloadDirectory = window.LocalDirectory;
            }
            _Controller.Settings.Save();
        }

        /// <summary>
        /// Copies a directory from one open SSH host to another. The copy needs two SSH sessions at once, so the
        /// window offers every open SSH session and the user picks the source and the target there.
        /// </summary>
        internal void CopyDirBetweenHosts()
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("Directory transfer");
                HostToHostCopyWindow window = new HostToHostCopyWindow(
                    activeSession,
                    _Controller.AllSessions.ToList(),
                    activeSession.TryExtractCurrentDir() ?? activeSession.LastDownloadDir);
                WindowOwnership.Attach(window, _Controller._Window);
                window.Show();
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// Opens the folder synchronization window for the active SSH session. Unlike a directory transfer, this
        /// compares both sides first and copies only the differences, with an optional deletion of the extra files.
        /// </summary>
        internal void Synchronize()
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("Folder synchronization");
                SynchronizeWindow window = new SynchronizeWindow(activeSession.Session)
                {
                    RemoteDirectory = activeSession.TryExtractCurrentDir() ?? activeSession.LastDownloadDir,
                    LocalDirectory = _Controller.Settings.DefaultDownloadDirectory
                };
                WindowOwnership.Attach(window, _Controller._Window);
                window.Show();
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void UploadDir()
        {
            try
            {
                DirectoryTransferWindow window = new DirectoryTransferWindow(RequireSshSession("Directory transfer").Session, isUpload: true)
                {
                    RemoteDirectory = _Controller.Settings.DefaultUploadDirectory
                };
                window.Closed += Frm_FormClosed;
                WindowOwnership.Attach(window, _Controller._Window);
                window.Show();
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <summary>
        /// Downloads several remote files, or folders as .tar.gz archives, into the default download directory. The
        /// directory is asked for once (when it is not set), not once per item.
        /// </summary>
        public void QuickDownloadMany(string[] remotePaths, bool archives)
        {
            try
            {
                if (remotePaths == null || remotePaths.Length == 0)
                {
                    return;
                }
                SessionWrapper activeSession = RequireSshSession("File transfer");
                string text = _Controller.Settings.DefaultDownloadDirectory;
                if (string.IsNullOrEmpty(text) || !Directory.Exists(text))
                {
                    text = LocalFolderBrowserWindow.Browse(text, "Select download directory");
                    if (text == null)
                    {
                        return;
                    }
                }
                for (int index = 0; index < remotePaths.Length; index++)
                {
                    // The download directory is opened once, for the last item, not once per item.
                    bool openWhenDone = _Controller.Settings.OpenLocalDirAfterDownload && index == remotePaths.Length - 1;
                    if (archives)
                    {
                        activeSession.DoDownloadArchive(remotePaths[index], text, openWhenDone);
                    }
                    else
                    {
                        activeSession.DoDownloadFile(remotePaths[index], text, openWhenDone);
                    }
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        public void QuickDownload(string fn = null)
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("File transfer");
                if (fn == null)
                {
                    fn = activeSession.CreateRemoteOpenFileDialog().PickPath();
                    if (fn == null)
                    {
                        return;
                    }
                }
                string text = _Controller.Settings.DefaultDownloadDirectory;
                if (string.IsNullOrEmpty(text) || !Directory.Exists(text))
                {
                    text = LocalFolderBrowserWindow.Browse(text, "Select download directory");
                    if (text == null)
                    {
                        return;
                    }
                }
                DoDownloadFile(fn, text, _Controller.Settings.OpenLocalDirAfterDownload);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <summary>
        /// Downloads a remote folder as a .tar.gz archive into the default download directory (asked for when it is not set).
        /// </summary>
        public void QuickDownloadArchive(string remoteDirectory)
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("File transfer");
                string text = _Controller.Settings.DefaultDownloadDirectory;
                if (string.IsNullOrEmpty(text) || !Directory.Exists(text))
                {
                    text = LocalFolderBrowserWindow.Browse(text, "Select download directory");
                    if (text == null)
                    {
                        return;
                    }
                }
                activeSession.DoDownloadArchive(remoteDirectory, text, _Controller.Settings.OpenLocalDirAfterDownload);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <summary>
        /// Asks how to follow a log file on the server (the last lines, a filter) and follows it like tail -f in a new
        /// terminal tab.
        /// </summary>
        public void FollowLog(string remotePath)
        {
            try
            {
                SessionWrapper session = RequireSshSession("Following a log");
                FollowLogWindow window = new FollowLogWindow(RemotePathUtils.GetFileName(remotePath))
                {
                    Owner = _Controller._Window
                };
                if (window.ShowDialog() == true)
                {
                    session.FollowLog(remotePath, window.Lines, window.Filter, window.FilterIsRegex, window.IgnoreCase);
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <summary>Runs a shell script that is on the server, from the folder it is in, in the active terminal.</summary>
        public void RunRemoteScript(string remotePath, string defaultInterpreter = "sh")
        {
            try
            {
                RequireSshSession("Running scripts").RunRemoteScript(remotePath, defaultInterpreter);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <summary>Installs .ipk or .apk packages that are on the OpenWrt device, with its package manager, in the active terminal.</summary>
        public void InstallRemotePackages(string[] remotePaths)
        {
            try
            {
                RequireSshSession("Installing packages").InstallRemotePackages(remotePaths);
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        /// <summary>Asks for a local shell script and runs it on the server in the active terminal.</summary>
        internal void RunScript()
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("Running scripts");
                string script = LocalFileDialogWindow.OpenFile(_Controller._Window, "Select a shell script to run on the server",
                    "Shell scripts (*.sh;*.ash;*.bash)|*.sh;*.ash;*.bash|All files (*.*)|*.*");
                if (script != null)
                {
                    activeSession.RunScript(script);
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        internal void DownloadFile()
        {
            try
            {
                SessionWrapper activeSession = RequireSshSession("File transfer");
                string text = activeSession.TryExtractCurrentDir() ?? activeSession.LastDownloadDir;
                SCPDownloadWindow scpDownloadWindow = new SCPDownloadWindow(activeSession.ExecuteAsyncCommand, text, showCheckBox: true)
                {
                    OpenLocalDirAfterDownload = _Controller.Settings.OpenLocalDirAfterDownload,
                    LocalDirectory = _Controller.Settings.DefaultDownloadDirectory
                };
                WindowOwnership.Attach(scpDownloadWindow, _Controller._Window);
                if (scpDownloadWindow.ShowDialog() == true)
                {
                    _Controller.Settings.DefaultDownloadDirectory = scpDownloadWindow.LocalDirectory;
                    _Controller.Settings.Save();
                    DoDownloadFile(scpDownloadWindow.RemoteFile, scpDownloadWindow.LocalDirectory, scpDownloadWindow.OpenLocalDirAfterDownload);
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
        }

        private void DoDownloadFile(string file, string localDir, bool openWhenDone)
        {
            _Controller.ActiveSession?.DoDownloadFile(file, localDir, openWhenDone);
        }
    }

    public class ToolStripImpl : INotifyPropertyChanged, IDisposable
    {
        private string _Status1;

        private string _Status2;

        private Visibility _ProgressVisibility;

        private double _Progress;

        private readonly MainWindowController _Controller;

        private readonly DispatcherTimer _Timer;

        private Visibility _StatusBarVisibility;

        private string _AiStatusText;

        private Visibility _AiStatusVisibility = Visibility.Collapsed;

        private Visibility _AiStopVisibility = Visibility.Collapsed;

        public string AiStatusText
        {
            get
            {
                return _AiStatusText;
            }
            set
            {
                if (!string.Equals(_AiStatusText, value, StringComparison.Ordinal))
                {
                    _AiStatusText = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("AiStatusText"));
                }
            }
        }

        public Visibility AiStatusVisibility
        {
            get
            {
                return _AiStatusVisibility;
            }
            set
            {
                if (_AiStatusVisibility != value)
                {
                    _AiStatusVisibility = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("AiStatusVisibility"));
                }
            }
        }

        public Visibility AiStopVisibility
        {
            get
            {
                return _AiStopVisibility;
            }
            set
            {
                if (_AiStopVisibility != value)
                {
                    _AiStopVisibility = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("AiStopVisibility"));
                }
            }
        }

        internal void SetAiStatus(string text, bool visible, bool stopVisible)
        {
            AiStatusText = text;
            AiStatusVisibility = visible ? Visibility.Visible : Visibility.Collapsed;
            AiStopVisibility = stopVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        public string Status1
        {
            get
            {
                return _Status1;
            }
            set
            {
                _Status1 = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Status1"));
            }
        }

        public string Status2
        {
            get
            {
                return _Status2;
            }
            set
            {
                _Status2 = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Status2"));
            }
        }

        public Visibility ProgressVisibility
        {
            get
            {
                return _ProgressVisibility;
            }
            set
            {
                _ProgressVisibility = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ProgressVisibility"));
            }
        }

        public Visibility StatusBarVisibility
        {
            get
            {
                return _StatusBarVisibility;
            }
            set
            {
                _StatusBarVisibility = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("StatusBarVisibility"));
            }
        }

        public double Progress
        {
            get
            {
                return _Progress;
            }
            set
            {
                _Progress = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Progress"));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public ToolStripImpl(MainWindowController controller, Dispatcher dispatcher)
        {
            _Controller = controller;
            _Timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250.0),
                IsEnabled = true
            };
            _Timer.Tick += (object sender, EventArgs e) =>
            {
                RefreshAndSendKeepalives();
            };
        }

        private static string TransferStatusPrefix(SessionWrapper session)
        {
            // "SCP" or "SFTP"; the panel title tells why SCP is used when SFTP was selected.
            return (session.TransferManager?.EffectiveProtocolName ?? "SCP").Split(' ')[0] + ": ";
        }

        public void RefreshAndSendKeepalives()
        {
            try
            {
                _Controller._Window.UpdateContextMenu();
                SessionWrapper activeSession = _Controller.ActiveSession;
                if (activeSession == null)
                {
                    Status1 = "No active session";
                    Status2 = null;
                    ProgressVisibility = Visibility.Collapsed;
                    return;
                }
                if (activeSession.IsDevice)
                {
                    Status1 = activeSession.DeviceStatusText;
                    Status2 = activeSession.DeviceTrafficText;
                    ProgressVisibility = Visibility.Collapsed;
                    return;
                }
                if (activeSession.IsPlaceholder)
                {
                    return;
                }
                SCPController.SCPStatistics valueOrDefault = (_Controller.ActiveSession?.SCPController?.SendUpdateEventsAndGetStatistics()).GetValueOrDefault();
                if (valueOrDefault.TotalActiveOrQueuedTransfers == 0)
                {
                    Status1 = TransferStatusPrefix(activeSession) + "No transfers";
                    ProgressVisibility = Visibility.Collapsed;
                }
                else
                {
                    ProgressVisibility = Visibility.Visible;
                    if (activeSession.TransferManager.IsPaused)
                    {
                        Status1 = TransferStatusPrefix(activeSession) + string.Format("paused ({1}/{2})", valueOrDefault.TotalTransfers, StringUtils.FormatSize(valueOrDefault.TotalDone), StringUtils.FormatSize(valueOrDefault.TotalSize));
                    }
                    else
                    {
                        Status1 = TransferStatusPrefix(activeSession) + $"{valueOrDefault.TotalTransfers} transfers ({StringUtils.FormatSize(valueOrDefault.TotalDone)}/{StringUtils.FormatSize(valueOrDefault.TotalSize)})";
                        if (valueOrDefault.TotalSize == 0L)
                        {
                            valueOrDefault.TotalSize = 1L;
                        }
                        if (valueOrDefault.TotalDone > valueOrDefault.TotalSize)
                        {
                            valueOrDefault.TotalDone = 0L;
                        }
                    }
                    Progress = (double)valueOrDefault.TotalDone * 1.0 / (double)valueOrDefault.TotalSize;
                }
                SshSession.SessionStats sessionStats = activeSession.Session.Statistics;
                Status2 = $"{StringUtils.FormatSize(sessionStats.BytesSent)}B sent, {StringUtils.FormatSize(sessionStats.BytesReceived)}B received";
            }
            catch (Exception exception)
            {
                Status1 = exception.Message;
                Status2 = null;
                ProgressVisibility = Visibility.Collapsed;
            }
        }

        public void Dispose()
        {
            _Timer.IsEnabled = false;
        }
    }

    private TerminalEventDispatcher _Worker = new TerminalEventDispatcher();

    private readonly MainWindow _Window;

    // How close to an edge of the terminal the mouse must be for that edge to count as "near". The same margin
    // is used for the auto-hidden scrollbars and for revealing the menu and the tab headers in minimalistic mode.
    private const int EdgeMargin = 30;

    public readonly Dispatcher Dispatcher;

    private ContextMenu _TerminalContextMenu;

    private Dock _SessionHeaderLocation;

    private Dock _TabHeaderLocation;

    private bool _HideHeadersAnyway;

    private int _ActiveSessionIndex;

    private Popup _VirtualTerminalPopup;

    private bool _HideTabHeaders;

    private Visibility _MainMenuVisibility;

    private bool _FullScreenMode;

    private Rect _PreFullScreenRect;

    private bool _MinimalisticMode;

    private bool _SuppressTerminalResizeEvents;

    private ITabContext _ActiveTab;

    public GlobalSettings Settings { get; private set; }

    // The standard API symbols (ApiSymbols.xml). Loaded at most once, on the first editor that needs them,
    // and only while the setting is on, so a switched-off feature never reads the file.
    private ApiSymbolDatabase _ApiSymbols;

    private ApiSymbolDatabase ApiSymbols
    {
        get
        {
            if (_ApiSymbols == null && Settings.Editor.ApiSymbols)
            {
                _ApiSymbols = ApiSymbolDatabase.Load();
            }
            return _ApiSymbols;
        }
    }

    public MenuCommandHandlersImpl MenuCommandHandlers { get; }

    public ToolStripImpl ToolStrip { get; }

    public Dock SessionHeaderLocation
    {
        get
        {
            return _SessionHeaderLocation;
        }
        set
        {
            _SessionHeaderLocation = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("SessionHeaderLocation"));
        }
    }

    public Dock TabHeaderLocation
    {
        get
        {
            return _TabHeaderLocation;
        }
        set
        {
            _TabHeaderLocation = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("TabHeaderLocation"));
        }
    }

    public bool HideHeaders
    {
        get
        {
            if (AllSessions.Count >= 3)
            {
                return _HideHeadersAnyway;
            }
            return true;
        }
    }

    public bool HideHeadersAnyway
    {
        set
        {
            _HideHeadersAnyway = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("HideHeaders"));
        }
    }

    public int ActiveSessionIndex
    {
        get
        {
            return _ActiveSessionIndex;
        }
        set
        {
            int oldValue = Math.Max(Math.Min(_ActiveSessionIndex, FirstPseudoPage - 1), 0);
            _ActiveSessionIndex = value;
            SessionWrapper activeSession = ActiveSession;
            if (activeSession != null && activeSession.IsPlaceholder)
            {
                Dispatcher.BeginInvoke((Delegate)(Action)(() =>
                {
                    ActiveSessionIndex = oldValue;
                }), DispatcherPriority.ContextIdle, new object[0]);
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ActiveSessionIndex"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ActiveSession"));
            OnActiveTabChanged(ActiveSession, ActiveSession?.ActiveTab);
            ActiveSession?.SCPController?.SendUpdateEventsAndGetStatistics();
            ToolStrip?.RefreshAndSendKeepalives();
        }
    }

    public SessionWrapper ActiveSession
    {
        get
        {
            if (_ActiveSessionIndex < 0 || _ActiveSessionIndex >= AllSessions.Count)
            {
                return null;
            }
            return AllSessions[_ActiveSessionIndex];
        }
    }

    public ObservableCollection<SessionWrapper> AllSessions { get; } = new ObservableCollection<SessionWrapper>();

    private int FirstPseudoPage => Enumerable.Range(0, AllSessions.Count).FirstOrDefault((int index) => AllSessions[index].IsPlaceholder);

    public bool HideTabHeaders
    {
        get
        {
            return _HideTabHeaders;
        }
        set
        {
            if (_HideTabHeaders != value)
            {
                _HideTabHeaders = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("HideTabHeaders"));
                ActiveSession?.RaiseHideHeadersChanged();
            }
        }
    }

    public Visibility MainMenuVisibility
    {
        get
        {
            return _MainMenuVisibility;
        }
        set
        {
            _MainMenuVisibility = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("MainMenuVisibility"));
        }
    }

    public ConnectionSelectionWindow.ControllerImpl NewConnectionController { get; private set; }

    public Visibility DebugVisibility => Visibility.Collapsed;

    /// <summary>
    /// Visibility of the "_Replay log" menu command. Replay works for SSH terminals and for device (COM / raw TCP /
    /// telnet) terminals, so it is shown whenever the active tab is a terminal of either kind — unlike the
    /// debug-only commands next to it.
    /// </summary>
    public Visibility ReplayVisibility
    {
        get
        {
            switch (ActiveSession?.ActiveTab)
            {
                case NormalTabContext normalTab:
                    return normalTab.Terminal == null ? Visibility.Collapsed : Visibility.Visible;
                case DeviceTabContext:
                    return Visibility.Visible;
                default:
                    return Visibility.Collapsed;
            }
        }
    }

    public string RemoteFileSaveHeader
    {
        get
        {
            if (!(ActiveSession?.ActiveTab is EditorTabContext editorTabContext))
            {
                return null;
            }
            return "Save " + RemotePathUtils.GetFileName(editorTabContext.FilePath);
        }
    }

    public Visibility SaveCommandVisibility
    {
        get
        {
            if (string.IsNullOrEmpty(RemoteFileSaveHeader))
            {
                return Visibility.Collapsed;
            }
            return Visibility.Visible;
        }
    }

    public Rect Bounds
    {
        get
        {
            return new Rect(_Window.Left, _Window.Top, _Window.Width, _Window.Height);
        }
        set
        {
            _Window.Left = value.Left;
            _Window.Top = value.Top;
            _Window.Width = value.Width;
            _Window.Height = value.Height;
        }
    }

    public bool FullScreenMode
    {
        get
        {
            return _FullScreenMode;
        }
        set
        {
            _FullScreenMode = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("FullScreenMode"));
            if (value)
            {
                _PreFullScreenRect = Bounds;
                ScreenRect bounds = SmarTTY.Native.DisplayMonitors.BoundsAt((int)_Window.Left, (int)_Window.Top);
                _Window.WindowState = WindowState.Normal;
                _Window.WindowStyle = WindowStyle.None;
                TerminalBackdrop.SetTitleBarVisible(_Window, visible: false);
                Bounds = new Rect((double)bounds.Left, (double)bounds.Top, (double)bounds.Width, (double)bounds.Height);
            }
            else
            {
                // A see-through window has no system frame (it is drawn with per-pixel alpha): it keeps its own title bar instead.
                if (TerminalBackdrop.IsSeeThroughWindow(_Window))
                {
                    TerminalBackdrop.SetTitleBarVisible(_Window, visible: true);
                }
                else
                {
                    _Window.WindowStyle = WindowStyle.SingleBorderWindow;
                }
                if (_PreFullScreenRect.Width > 0.0 && _PreFullScreenRect.Height > 0.0)
                {
                    Bounds = _PreFullScreenRect;
                }
            }
            UpdateResizeMode();
        }
    }

    public bool MinimalisticMode
    {
        get
        {
            return _MinimalisticMode;
        }
        set
        {
            _MinimalisticMode = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("MinimalisticMode"));
            ToolStrip.StatusBarVisibility = BoolToVisibility(!value);
            UpdateResizeMode();
        }
    }

    public bool SuppressTerminalResizeEvents
    {
        get
        {
            return _SuppressTerminalResizeEvents;
        }
        set
        {
            _SuppressTerminalResizeEvents = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("SuppressTerminalResizeEvents"));
            if ((ActiveSession?.ActiveTab as NormalTabContext)?.Terminal is WpfTerminal wpfTerminal)
            {
                wpfTerminal.LayoutSuspended = value;
            }
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;

    public event Action OnLastSessionClosed;

    public event Action CloseNewConnectionPopup;

    public void HandleShortcut(VirtualTerminalPopupSummary.FileOrDirectoryInfo fdi)
    {
        try
        {
            if (fdi.IsDirectory)
            {
                ActiveSession?.CreateNewTerminalPage(virtualMode: true, default, fdi.FullPath);
            }
            else
            {
                MenuCommandHandlers.CreateNewEditorTab(ActiveSession, fdi.FullPath);
            }
        }
        catch (Exception exception)
        {
            MessageBoxes.Exception(exception);
        }
    }

    /// <summary>
    /// Asks whether to save every editor with unsaved changes before the main window closes.
    /// Returns false when the user cancelled or a save failed: the window must then stay open.
    /// </summary>
    public bool ConfirmCloseUnsavedEditors()
    {
        foreach (SessionWrapper session in AllSessions.ToList())
        {
            if (!ConfirmCloseUnsavedEditors(session))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The same question for the editors of one session, asked before the session is closed (its close button): the
    /// editors went away with it and the unsaved changes with them.
    /// </summary>
    public bool ConfirmCloseUnsavedEditors(SessionWrapper session)
    {
        foreach (EditorTabContext editorTab in session.Tabs.OfType<EditorTabContext>().ToList())
        {
            if (!editorTab.Editor.IsModified)
            {
                continue;
            }
            switch (MessageBoxes.YesNoCancel("Save " + editorTab.FilePath + "?"))
            {
                case System.Windows.MessageBoxResult.Yes:
                    if (!editorTab.Editor.TrySave())
                    {
                        return false;
                    }
                    break;
                case System.Windows.MessageBoxResult.No:
                    // The changes are given up on purpose: no draft of them is kept.
                    editorTab.Editor.DiscardDraft();
                    break;
                case System.Windows.MessageBoxResult.Cancel:
                    return false;
            }
        }
        return true;
    }

    public void ExportPreferences(CommonGUIPreferences prefs)
    {
        prefs.FullScreen = FullScreenMode;
        prefs.Minimalistic = MinimalisticMode;
    }

    private void UpdateResizeMode()
    {
        if (FullScreenMode)
        {
            _Window.ResizeMode = ResizeMode.NoResize;
        }
        else
        {
            _Window.ResizeMode = (MenuCommandHandlers.MinimalisticMode ? ResizeMode.CanResize : ResizeMode.CanResizeWithGrip);
        }
    }

    // A colour of the settings as the WPF views take it.
    private static RgbColor Rgb(DeviceTerminalSettings.ColorWrapper color)
    {
        return color;
    }

    private void ApplyEditorSettings(RemoteFileEditor edit)
    {
        TextView.WpfTextEditor view = (TextView.WpfTextEditor)edit.TextView;
        GlobalSettings.EditorColors effectiveColors = Settings.Editor.GetEffectiveColors(Settings.IsLightTheme);
        view.SetColors(Rgb(effectiveColors.BackColor), Rgb(effectiveColors.TextColor), Rgb(effectiveColors.LineNumberBackground), Rgb(effectiveColors.LineNumberForeground));
        // The font of the WinForms editor: Courier New of 12 points, with the zoom of the editor.
        view.SetFont("Courier New", 12);
        view.TabSize = Settings.Editor.TabSize;
        view.InsertSpaces = Settings.Editor.InsertSpaces;
        view.ShowLineNumbers = Settings.Editor.ShowLineNumbers;
        view.ShowTabs = Settings.Editor.ShowTabs;
        view.ShowAllCharacters = Settings.Editor.ShowAllCharacters;
        view.WordWrap = Settings.Editor.WordWrap;
        edit.HexEditor.LoadViewOptions(
            Settings.Editor.HexBytesPerRow > 0 ? Settings.Editor.HexBytesPerRow : 16,
            Settings.Editor.HexGroupSize > 0 ? Settings.Editor.HexGroupSize : 1,
            Settings.Editor.HexBigEndian,
            Settings.Editor.HexColorByValue,
            Settings.Editor.HexShowDataInspector);
        view.FontZoom = Settings.Editor.FontZoom > 0f ? Settings.Editor.FontZoom : 1f;
        view.CompletionEnabled = Settings.Editor.Autocompletion;
        view.CompletionOnTyping = Settings.Editor.AutocompletionOnTyping;
        view.ApiSymbols = Settings.Editor.ApiSymbols ? ApiSymbols : null;
        ApplySyntaxHighlighting(edit);
        // The inline messages of a check follow the editor theme.
        edit.RefreshMessageColors();
        // The settings window can switch the character marks too, so the tool bar and the menu show the new state.
        if (edit.Tag is EditorTabContext editorTab)
        {
            editorTab.Commands.RefreshState();
        }
    }

    /// <summary>Gives every open file editor the zoom just chosen in one of them.</summary>
    private void ApplyEditorZoom(float zoom)
    {
        Settings.Editor.FontZoom = zoom;
        Settings.Save();
        foreach (SessionWrapper session in AllSessions)
        {
            foreach (ITabContext tab in session.Tabs)
            {
                if (tab is EditorTabContext editorTab)
                {
                    editorTab.TextView.FontZoom = zoom;
                }
            }
        }
    }

    private void ApplySyntaxHighlighting(RemoteFileEditor edit)
    {
        GlobalSettings.EditorColors effectiveColors = Settings.Editor.GetEffectiveColors(Settings.IsLightTheme);
        TokenCache.LineTokenizer tokenizer = null;
        SyntaxHighlighting.Language language = SyntaxHighlighting.Language.Plain;
        // A syntax chosen by hand works even when the automatic highlighting is switched off in the settings.
        if (Settings.Editor.SyntaxHighlighting || edit.SyntaxOverride != null)
        {
            // The first line is only known once the file is loaded (see the LoadCompleted handler): it lets
            // scripts without an extension be recognized by their "#!" line.
            language = edit.DetectSyntax();
            tokenizer = SyntaxHighlighting.GetTokenizer(language);
        }

        edit.ReportLanguage(language);
        // The colours of the token types, the first for the plain text (none without a tokenizer: everything in the colour of the text).
        ((TextView.WpfTextEditor)edit.TextView).SetSyntax(tokenizer, tokenizer == null ? null : new RgbColor[]
        {
            Rgb(effectiveColors.TextColor),
            Rgb(effectiveColors.KeywordColor),
            Rgb(effectiveColors.StringColor),
            Rgb(effectiveColors.CommentColor),
            Rgb(effectiveColors.NumberColor),
            Rgb(effectiveColors.VariableColor),
            Rgb(effectiveColors.SectionColor),
            Rgb(effectiveColors.PreprocessorColor)
        });
    }

    // The headers of the minimalistic mode follow the mouse at the edges of the WPF text view of a file tab, as for a WPF terminal (the view draws
    // its own scroll bars).
    private void WpfEditor_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!(sender is FrameworkElement view) || e.LeftButton == System.Windows.Input.MouseButtonState.Pressed || e.RightButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            return;
        }
        System.Windows.Point point = e.GetPosition(view);
        ScreenEdgeUtils.EdgeFlags edgeFlags = ScreenEdgeUtils.EdgeFlags.None;
        if (point.X < EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Left;
        }
        if (point.Y < EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Top;
        }
        if (point.X > view.ActualWidth - EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Right;
        }
        if (point.Y > view.ActualHeight - EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Bottom;
        }
        UpdateMinimalisticModeVisibility(edgeFlags);
    }

    public MainWindowController(MainWindow wnd)
    {
        _Window = wnd;
        Border popupBorder = new Border
        {
            Child = (UIElement)new VirtualTerminalPopup(this)
        };
        // The popup is not part of the window, so the theme frame (background, text colour) is set explicitly.
        popupBorder.SetResourceReference(FrameworkElement.StyleProperty, "PopupBorder");
        _VirtualTerminalPopup = new Popup
        {
            Child = (UIElement)popupBorder,
            AllowsTransparency = true,
            StaysOpen = true,
            Focusable = false
        };
        Settings = GlobalSettings.Load() ?? new GlobalSettings();
        MenuCommandHandlers = new MenuCommandHandlersImpl(this);
        ToolStrip = new ToolStripImpl(this, ((DispatcherObject)wnd).Dispatcher);
        Dispatcher = ((DispatcherObject)wnd).Dispatcher;
        _TerminalContextMenu = CreateTerminalContextMenu();
        AllSessions.Add(new SessionWrapper(this, null, null));
        CommonGUIPreferences commonGUIPreferences = GuiPreferencesStore.Current;
        if (commonGUIPreferences != null)
        {
            MinimalisticMode = commonGUIPreferences.Minimalistic;
            FullScreenMode = commonGUIPreferences.FullScreen;
        }
        ApplyGlobalVisualSettings();
        ApplyMcpSettings();
    }

    // The local MCP server that lets an AI agent on this computer inspect and control the terminals ('AI agent access').
    private McpTerminalHost _McpHost;

    private McpPipeServer _McpServer;

    private int _McpStatusUpdatePending;

    /// <summary>Starts, stops and applies the MCP server after the settings or AI access change (UI thread).</summary>
    public void ApplyMcpSettings()
    {
        Settings.McpServer ??= new McpServerSettings();
        if (Settings.McpServer.Enabled)
        {
            EnsureMcpServer();
        }
        else
        {
            StopMcpServer(interruptCommands: true);
        }
        UpdateAiStatus();
    }

    /// <summary>Stop AI from the status bar: cancels active agent requests, interrupts running run_command commands and revokes access by turning the setting off.</summary>
    public void StopAiAccess()
    {
        if (Settings.McpServer == null)
        {
            Settings.McpServer = new McpServerSettings();
        }
        if (Settings.McpServer.Enabled)
        {
            Settings.McpServer.Enabled = false;
            Settings.Save();
        }
        ApplyMcpSettings();
    }

    private void EnsureMcpServer()
    {
        if (_McpHost == null)
        {
            _McpHost = new McpTerminalHost(this);
            _McpHost.ActivityChanged += OnMcpActivityChanged;
        }
        if (_McpServer != null && _McpServer.IsRunning)
        {
            return;
        }
        if (_McpServer != null)
        {
            StopMcpServer(interruptCommands: false);
        }
        McpPipeServer server = new McpPipeServer();
        _McpServer = server;
        server.StatusChanged += OnMcpStatusChanged;
        server.Start(_McpHost);
    }

    private void StopMcpServer(bool interruptCommands)
    {
        McpPipeServer server = _McpServer;
        _McpServer = null;
        if (_McpHost != null)
        {
            _McpHost.RevokeAll(interruptCommands);
        }
        if (server != null)
        {
            server.StatusChanged -= OnMcpStatusChanged;
            server.Stop();
            server.Dispose();
        }
    }

    private void OnMcpActivityChanged()
    {
        PostMcpStatusUpdate();
    }

    private void OnMcpStatusChanged()
    {
        PostMcpStatusUpdate();
    }

    private void PostMcpStatusUpdate()
    {
        if (Dispatcher == null)
        {
            return;
        }
        if (Interlocked.Exchange(ref _McpStatusUpdatePending, 1) != 0)
        {
            return;
        }
        try
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                Interlocked.Exchange(ref _McpStatusUpdatePending, 0);
                UpdateAiStatus();
            }), DispatcherPriority.Normal);
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _McpStatusUpdatePending, 0);
        }
    }

    private void UpdateAiStatus()
    {
        bool enabled = Settings?.McpServer?.Enabled == true;
        if (!enabled)
        {
            ToolStrip?.SetAiStatus(null, visible: false, stopVisible: false);
            return;
        }
        int active = _McpHost?.ActiveOperationCount ?? 0;
        string text;
        if (active > 0)
        {
            string tools = _McpHost?.ActiveToolSummary;
            text = "AI: working" + (string.IsNullOrEmpty(tools) ? "" : " - " + tools) + (active > 1 ? " (" + active + " active)" : "");
        }
        else if (_McpServer == null)
        {
            text = "AI: starting...";
        }
        else if (!string.IsNullOrEmpty(_McpServer.FaultMessage))
        {
            text = "AI: unavailable (" + _McpServer.FaultMessage + ")";
        }
        else if (_McpServer.IsRunning)
        {
            int connections = _McpServer.ConnectionCount;
            text = connections <= 0 ? "AI: access enabled" : (connections == 1 ? "AI: agent connected" : "AI: " + connections + " agents connected");
        }
        else
        {
            text = "AI: unavailable";
        }
        ToolStrip?.SetAiStatus(text, visible: true, stopVisible: true);
    }

    // The terminal that opened the menu.
    private ITerminalSurface _MenuOpenedBy;

    // The terminal the menu was opened on, or the one of the active tab.
    private ITerminalSurface MenuTerminal => _MenuOpenedBy ?? (ActiveSession?.ActiveTab as NormalTabContext)?.Terminal;

    // The items of the terminal menu whose state is worked out when it opens.
    private MenuItem _PasteLineByLineItem;

    private MenuItem _CommandHistoryItem;

    /// <summary>
    /// The context menu of the terminals of the tabs (WPF since stage 4A; it was a WinForms <c>ContextMenuStrip</c>): Quick commands (made again
    /// each time it opens), Copy, Paste, Paste special, Command history, Copy All, Clear, New Tab, Close Tab.
    /// </summary>
    private ContextMenu CreateTerminalContextMenu()
    {
        ContextMenu menu = new ContextMenu();
        menu.Items.Add(WpfMenus.Item("Copy", "copy", () =>
        {
            if (MenuTerminal != null)
            {
                MenuTerminal.CopySelection();
            }
            else
            {
                (ActiveSession?.ActiveTab as EditorTabContext)?.Editor.CopySelection();
            }
        }));
        menu.Items.Add(WpfMenus.Item("Paste", "paste", () =>
        {
            if (MenuTerminal != null)
            {
                MenuTerminal.Paste();
            }
            else
            {
                (ActiveSession?.ActiveTab as EditorTabContext)?.Editor.Paste();
            }
        }));
        MenuItem pasteSpecialMenu = WpfMenus.Item("Paste special", null, null);
        pasteSpecialMenu.Items.Add(WpfMenus.Item("Paste as one line (lines joined with a space)", null, () => PasteSpecial(PasteMode.OneLineSpaces)));
        pasteSpecialMenu.Items.Add(WpfMenus.Item("Paste as one line (lines joined with &&)", null, () => PasteSpecial(PasteMode.OneLineAnd)));
        _PasteLineByLineItem = WpfMenus.Item("Paste line by line (wait for each command)", null, () => PasteSpecial(PasteMode.LineByLine),
            "Smart Terminal: runs the pasted commands one after another, each when the previous one has ended; stops at a failed command.");
        pasteSpecialMenu.Items.Add(_PasteLineByLineItem);
        menu.Items.Add(pasteSpecialMenu);
        _CommandHistoryItem = WpfMenus.Item("Command history...", "find", ShowCommandHistory,
            "Search the commands of this tab and put one into the command line (Enter runs it); a Smart Terminal tab can also delete them");
        menu.Items.Add(_CommandHistoryItem);
        menu.Items.Add(WpfMenus.Item("Copy All", "copy", CopyAll));
        menu.Items.Add(WpfMenus.Item("Clear", "clear", () => MenuTerminal?.ClearOutput()));
        menu.Items.Add(WpfMenus.Item("New Tab", "add", () => ActiveSession?.CreateNewTerminalPage()));
        menu.Items.Add(WpfMenus.Item("Close Tab", "delete", CloseActivePage));
        return menu;
    }

    /// <summary>Opens the menu of the terminals on <paramref name="terminal"/>, at the mouse.</summary>
    private void ShowTerminalContextMenu(WpfTerminal terminal)
    {
        _MenuOpenedBy = terminal;
        ITerminalSurface target = ContextMenuTerminal(out SessionWrapper targetSession);
        // A classic tab reads the history file of the shell, which a Windows server does not have.
        _CommandHistoryItem.IsEnabled = target is WpfSmartTerminal || (target != null && targetSession?.Session != null && !targetSession.IsWindowsHost);
        // Only the Smart Terminal knows when a command has ended.
        _PasteLineByLineItem.IsEnabled = target is WpfSmartTerminal;
        // The "Quick commands" sub menu goes on top of the menu; it is made again each time the menu opens, from the list as it is saved now.
        AddQuickCommandItems();
        WpfMenus.OpenAtMouse(_TerminalContextMenu, terminal);
    }

    // The terminal the menu was opened on (or the one of the active tab) and its session.
    private ITerminalSurface ContextMenuTerminal(out SessionWrapper session)
    {
        ITerminalSurface terminal = MenuTerminal;
        session = ActiveSession?.Tabs.OfType<NormalTabContext>().Any((NormalTabContext page) => page.Terminal == terminal) == true
            ? ActiveSession
            : AllSessions.FirstOrDefault((SessionWrapper candidate) => candidate.Tabs.OfType<NormalTabContext>().Any((NormalTabContext page) => page.Terminal == terminal));
        return terminal;
    }

    /// <summary>"Command history..." of the terminal menu: the window that searches, puts in and deletes commands.</summary>
    private void ShowCommandHistory()
    {
        ITerminalSurface terminal = ContextMenuTerminal(out SessionWrapper session);
        CommandHistorySource source = CreateCommandHistorySource(terminal, session);
        if (source == null)
        {
            return;
        }
        try
        {
            CommandHistoryWindow.Open(_Window, source);
        }
        catch (Exception exception)
        {
            MessageBoxes.Exception(exception);
        }
    }

    /// <summary>
    /// A Smart Terminal tab shows the history of the session and can delete commands: from every Smart Terminal tab of
    /// the session at once and from the history file on the server. A classic shell tab only reads that file, since the
    /// shell keeps its own history, and only puts a command into the terminal.
    /// </summary>
    private CommandHistorySource CreateCommandHistorySource(ITerminalSurface terminal, SessionWrapper session)
    {
        if (terminal == null || session == null)
        {
            return null;
        }
        if (terminal is WpfSmartTerminal smart)
        {
            List<string> commands = smart.GetCommandHistory();
            ShellCompletionAnalyzer analyzer = smart.ShellAnalyzer;
            string file = analyzer?.HistoryFileIfKnown ?? "the history file";
            return new CommandHistorySource
            {
                Title = smart.Title,
                Load = () => commands,
                Delete = (IReadOnlyList<string> removed) =>
                {
                    analyzer?.RemoveFromHistory(removed, (bool written) =>
                    {
                        if (!written)
                        {
                            Dispatcher.BeginInvoke(new Action(() => MessageBoxes.Warning("The commands are gone from the history in SmarTTY, but " + file + " on the server could not be changed (no awk there, or no permission to write the file).")));
                        }
                    });
                    foreach (WpfSmartTerminal tab in session.Tabs.OfType<NormalTabContext>().Select((NormalTabContext page) => page.Terminal).OfType<WpfSmartTerminal>())
                    {
                        tab.ForgetCommands(removed);
                    }
                },
                DeleteWarning = "They are also removed from " + file + " on the server. A shell that runs there now (a classic terminal tab, another SSH login) keeps its own copy of the history and may write them back to the file when it exits.",
                Insert = (string command) =>
                {
                    smart.PutCommand(command);
                    smart.FocusTerminal();
                }
            };
        }
        if (session.Session == null || session.IsWindowsHost)
        {
            return null;
        }
        ShellCompletionAnalyzer shellAnalyzer = session.ProvideAnalyzer();
        string historyFile = shellAnalyzer.HistoryFileIfKnown ?? "its history file";
        return new CommandHistorySource
        {
            Title = terminal.Title,
            // Enumerable.Reverse by name: with C# 14 array.Reverse() binds to the in-place MemoryExtensions.Reverse (void).
            Load = () => CommandHistoryEditing.Distinct(Enumerable.Reverse(shellAnalyzer.GetHistory(TimeSpan.FromSeconds(15)))),
            Note = "The shell of this tab keeps its own history. The list is read from " + historyFile + " on the server, which a running shell usually writes only when it exits, so its newest commands may be missing. Commands can be deleted in a Smart Terminal tab.",
            Insert = (string command) =>
            {
                terminal.InsertCommand(command);
                terminal.FocusTerminal();
            }
        };
    }

    // The "Quick commands" sub menu (and the separator after it) in the menu of the terminal, removed and added again each time it opens.
    private readonly List<System.Windows.Controls.Control> _QuickCommandItems = new List<System.Windows.Controls.Control>();

    private void AddQuickCommandItems()
    {
        foreach (System.Windows.Controls.Control old in _QuickCommandItems)
        {
            _TerminalContextMenu.Items.Remove(old);
        }
        _QuickCommandItems.Clear();
        ITerminalSurface terminal = MenuTerminal;
        SessionWrapper session = ActiveSession?.Tabs.OfType<NormalTabContext>().Any(tab => tab.Terminal == terminal) == true
            ? ActiveSession
            : AllSessions.FirstOrDefault(candidate => candidate.Tabs.OfType<NormalTabContext>().Any(tab => tab.Terminal == terminal));
        if (terminal == null || session == null)
        {
            return;
        }
        bool scriptsPossible = session.Session != null && !session.IsWindowsHost;
        // The commands are not put into the menu itself (a long list pushes Copy, Paste... away): they are in one sub menu.
        MenuItem quickCommandsMenu = WpfMenus.Item("Quick commands", "terminal", null,
            "Your commands and scripts (Tools > Quick commands...): chosen one is put into the command line, Enter runs it");
        int commandCount = 0;
        foreach (QuickCommand item in QuickCommandRules.MenuItems(QuickCommandStore.LoadForMenu(), scriptsPossible))
        {
            QuickCommand chosen = item;
            quickCommandsMenu.Items.Add(WpfMenus.Item(WpfMenus.PlainText(chosen.MenuText), chosen.Kind == QuickCommandKind.Script ? "run" : "terminal",
                () => session.InsertQuickCommand(chosen, terminal),
                chosen.Kind == QuickCommandKind.Script
                    ? "Puts the script " + chosen.FileName + " into the current folder, makes it executable and types ./" + chosen.FileName + " (press Enter to run it)"
                    : QuickCommandRules.ToCommandLine(chosen.Text) + Environment.NewLine + "(press Enter to run it)"));
            commandCount++;
        }
        if (commandCount > 0)
        {
            quickCommandsMenu.Items.Add(new Separator());
        }
        quickCommandsMenu.Items.Add(WpfMenus.Item(commandCount == 0 ? "Add quick commands..." : "Quick commands...", "edit", ShowQuickCommands,
            "Commands and scripts that this menu puts into the command line"));
        _QuickCommandItems.Add(quickCommandsMenu);
        _QuickCommandItems.Add(new Separator());
        for (int i = 0; i < _QuickCommandItems.Count; i++)
        {
            _TerminalContextMenu.Items.Insert(i, _QuickCommandItems[i]);
        }
    }

    /// <summary>Tools > Quick commands: the window that edits the commands and scripts of the menu of the terminal.</summary>
    internal void ShowQuickCommands()
    {
        try
        {
            QuickCommandsWindow window = new QuickCommandsWindow();
            WindowOwnership.Attach(window, _Window);
            window.ShowDialog();
        }
        catch (Exception exception)
        {
            MessageBoxes.Exception(exception);
        }
    }

    private static Dock HeaderOrientationToDock(HeaderOrientation orient)
    {
        return orient switch
        {
            HeaderOrientation.Top => Dock.Top,
            HeaderOrientation.Left => Dock.Left,
            HeaderOrientation.Right => Dock.Right,
            HeaderOrientation.Bottom => Dock.Bottom,
            _ => Dock.Bottom,
        };
    }

    private void ApplyGlobalVisualSettings()
    {
        TabHeaderLocation = HeaderOrientationToDock(Settings.TabHeaderOrientation);
        SessionHeaderLocation = HeaderOrientationToDock(Settings.SessionHeaderOrientation);
        ThemeManager.Apply(Settings);
        // The see-through background of the terminals: the window and its tabs (each terminal draws its own with that alpha).
        TerminalBackdrop.Apply(_Window as Window, Settings.TerminalOpacityPercent, Settings.TerminalBlurBehind);
    }

    /// <summary>
    /// Applies the terminal colours of a colour scheme to the SSH terminal tabs of this window now (the settings window's
    /// Apply preview); the saved settings and the rest of the terminal settings are not touched.
    /// </summary>
    internal void PreviewTerminalColors(GlobalSettings previewSettings)
    {
        if (previewSettings == null)
        {
            return;
        }
        foreach (SessionWrapper session in AllSessions)
        {
            foreach (ITabContext tab in session.Tabs)
            {
                if (tab is NormalTabContext { Terminal: WpfTerminal terminal } && !terminal.IsDisposed)
                {
                    terminal.ApplyTerminalColors(previewSettings);
                }
            }
        }
    }

    private void CloseActivePage()
    {
        SessionWrapper activeSession = ActiveSession;
        if (activeSession != null)
        {
            (activeSession.ActiveTab as ICloseableElement)?.Close();
        }
    }

    private void CopyAll()
    {
        ITabContext activeTab = ActiveSession?.ActiveTab;
        if (activeTab is DeviceTabContext deviceTab)
        {
            deviceTab.Terminal.CopyAll();
            return;
        }
        if (activeTab is NormalTabContext normalTab)
        {
            normalTab.Terminal.CopyAll();
            return;
        }
        (activeTab as EditorTabContext)?.Editor.CopyAll();
    }

    internal TcpClient CreateX11Connection()
    {
        return XServerLaunchWindow.CreateX11ConnectionFromArbitraryThread(Dispatcher, Settings, (Window)_Window);
    }

    internal SessionWrapper AddSession(SshSession session, SSHConnectionSettings connectionSettings, bool createFirstPage)
    {
        int firstPseudoPage = FirstPseudoPage;
        SessionWrapper sessionWrapper = new SessionWrapper(this, session, connectionSettings);
        if (createFirstPage)
        {
            sessionWrapper.CreateNewTerminalPage();
        }
        sessionWrapper.ShowNewSessionTab = AllSessions.Count == 1;
        AllSessions.Insert(firstPseudoPage, sessionWrapper);
        HookSessionCollection();
        ActiveSessionIndex = firstPseudoPage;
        return sessionWrapper;
    }

    private bool _SessionCollectionHooked;

    private void HookSessionCollection()
    {
        if (!_SessionCollectionHooked)
        {
            _SessionCollectionHooked = true;
            AllSessions.CollectionChanged += AllSessions_CollectionChanged;
        }
    }

    /// <summary>
    /// Opens a COM-port or raw-TCP terminal as a session next to the SSH sessions.
    /// Different ports can be open at the same time. A port that is already open is not opened a second time:
    /// its existing session is activated instead (and reconnected if it was closed), because a COM port has one owner.
    /// </summary>
    internal SessionWrapper AddDeviceSession(DeviceTerminalSettings settings)
    {
        if (settings?.Connection == null || !settings.Connection.IsValid())
        {
            throw new ArgumentException("The device connection is not specified.", nameof(settings));
        }
        string exclusiveKey = DeviceTabContext.MakeExclusiveKey(settings.Connection);
        if (exclusiveKey != null)
        {
            SessionWrapper existing = AllSessions.FirstOrDefault((SessionWrapper candidate) => candidate.DeviceExclusiveKey == exclusiveKey);
            if (existing != null)
            {
                ActiveSessionIndex = AllSessions.IndexOf(existing);
                existing.DeviceTab?.Terminal.ReconnectIfClosed();
                return existing;
            }
        }
        int firstPseudoPage = FirstPseudoPage;
        DeviceTerminalSettings sessionSettings = CloneForSession(settings);
        string title = MakeUniqueDeviceTitle(DeviceConnections.GetConnectionTitle(sessionSettings.Connection));
        SessionWrapper sessionWrapper = SessionWrapper.CreateDeviceSession(this, sessionSettings, title);
        sessionWrapper.DeviceTab.Terminal.CompletionPopupRequested += MainWindowController_VirtualTerminalPopupRequested;
        sessionWrapper.DeviceTab.Terminal.OpenFileRequested += DeviceTab_OpenFileRequested;
        sessionWrapper.DeviceTab.Terminal.TextTerminal.MouseMove += WpfTerminal_MouseMove;
        sessionWrapper.DeviceTab.Terminal.TextTerminal.CtrlTabPressed += (WpfTerminal source, bool shift) => ActiveSession?.OnCtrlTabPressed(shift);
        sessionWrapper.ShowNewSessionTab = AllSessions.Count == 1;
        AllSessions.Insert(firstPseudoPage, sessionWrapper);
        HookSessionCollection();
        ActiveSessionIndex = firstPseudoPage;
        return sessionWrapper;
    }

    // Every tab works on its own copy: changing the baud rate or the encoding in one tab must not leak into the
    // saved connection list item it was opened from, or into another tab opened from the same item.
    private static DeviceTerminalSettings CloneForSession(DeviceTerminalSettings source)
    {
        DeviceTerminalSettings clone = source.Clone();
        if (source.Connection is DeviceTerminalSettings.ConnectionSettings.Serial serial)
        {
            clone.Connection = serial.Clone();
        }
        else if (source.Connection is DeviceTerminalSettings.ConnectionSettings.Tcp tcp)
        {
            // Clone() keeps the kind of the endpoint: a telnet connection must stay a telnet connection.
            clone.Connection = tcp.Clone();
        }
        else if (source.Connection is DeviceTerminalSettings.ConnectionSettings.Netconsole netconsole)
        {
            // The input mode and the echo are switched per tab.
            clone.Connection = netconsole.Clone();
        }
        else if (source.Connection is DeviceTerminalSettings.ConnectionSettings.LocalConsole console)
        {
            clone.Connection = console.Clone();
        }
        return clone;
    }

    private string MakeUniqueDeviceTitle(string baseTitle)
    {
        string title = baseTitle;
        int suffix = 2;
        while (AllSessions.Any((SessionWrapper candidate) => candidate.IsDevice && string.Equals(candidate.Title, title, StringComparison.OrdinalIgnoreCase)))
        {
            title = baseTitle + " #" + suffix++;
        }
        return title;
    }

    private void AllSessions_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("HideHeaders"));
        if (AllSessions.Count == 2 && !AllSessions[0].IsPlaceholder)
        {
            AllSessions[0].ShowNewSessionTab = true;
        }
        else if (AllSessions.Count > 2 && !AllSessions[0].IsPlaceholder)
        {
            AllSessions[0].ShowNewSessionTab = false;
        }
    }

    public void BeginInvoke(Action a)
    {
        Dispatcher.BeginInvoke((Delegate)a, new object[0]);
    }

    public WpfTerminal CreateNewTerminal(SessionWrapper session, InitialCommand initialCommand, bool virtualMode, string initialDirForVirtualMode = null)
    {
        if (!virtualMode)
        {
            return CreateClassicTerminal(session, initialCommand);
        }
        // The Smart Terminal on the WPF terminal (stage 2C). The session the tab is created for is not necessarily the active one yet.
        WpfSmartTerminal vt = new WpfSmartTerminal(session, initialDirForVirtualMode)
        {
            Tag = new TerminalTag
            {
                Session = session
            }
        };
        vt.EndOfInputRequested += (object sender, EventArgs e) =>
        {
            session.CloseTabPageForControl(vt);
        };
        vt.CompletionPopupRequested += MainWindowController_VirtualTerminalPopupRequested;
        vt.OpenFileRequested += Vt_FileOpenRequested;
        vt.ByteOrientedLineEditing = session.UsesByteOrientedLineEditing(smartTerminal: true);
        vt.LostKeyboardFocus += (object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) =>
        {
            // The completion list belongs to the terminal that has the keyboard (ActiveTerminal_LostFocus of the WinForms terminal).
            if (!vt.IsKeyboardFocusWithin)
            {
                _VirtualTerminalPopup.IsOpen = false;
            }
        };
        ConfigureWpfTerminal(vt, session);
        if (initialCommand.Echo && !string.IsNullOrEmpty(initialCommand.Command))
        {
            vt.ProcessOutput(initialCommand.Command + "\r\n");
        }
        return vt;
    }

    // What every WPF terminal of a tab gets from the window: the settings, the input dispatcher, the menus, the shortcuts and the mouse at the edges.
    private void ConfigureWpfTerminal(WpfTerminal terminal, SessionWrapper session)
    {
        terminal.InputDispatcher = _Worker;
        terminal.AppSettings = Settings;
        terminal.CaretWhenUnfocused = false;
        // Pasted line breaks reach the remote program as Enter (CR), as in other terminal emulators.
        terminal.PasteLineBreak = "\r";
        terminal.AutoWrap = Settings.AutoWrapLines;
        // The font of the settings, or the default of the WinForms terminal (Courier New, 12 points) when none is set; EffectiveFont is both.
        ApplyTerminalSettings(terminal, Settings.EffectiveFont);
        // A very large paste can be sent as a file instead of being typed into the terminal.
        terminal.LargePasteUploadRequested += (WpfTerminal source, string text) => session.UploadPastedText(text, source);
        terminal.ContextMenuRequested += (WpfTerminal source, System.Windows.Point screen) => ShowTerminalContextMenu(source);
        terminal.ShortcutKey += WpfTerminal_ShortcutKey;
        terminal.CtrlTabPressed += (WpfTerminal source, bool shift) => ActiveSession?.OnCtrlTabPressed(shift);
        terminal.KeyUp += (object sender, System.Windows.Input.KeyEventArgs e) =>
        {
            if (e.Key == System.Windows.Input.Key.LeftCtrl || e.Key == System.Windows.Input.Key.RightCtrl)
            {
                ActiveSession?.OnCtrlReleased();
            }
        };
        terminal.MouseMove += WpfTerminal_MouseMove;
    }

    // A classic terminal tab (a shell or a command in a PTY of its own) on the WPF terminal (stage 2B).
    private WpfTerminal CreateClassicTerminal(SessionWrapper session, InitialCommand initialCommand)
    {
        WpfTerminal terminal = new WpfTerminal();
        terminal.HighlightLogLevels = initialCommand.HighlightLogLevels;
        // Decided before the shell starts: the PTY of a byte-counting shell is opened without IUTF8.
        terminal.ByteOrientedLineEditing = session.UsesByteOrientedLineEditing(smartTerminal: false);
        // Ctrl+click on a file name in the output opens it in the editor; relative names are resolved against the directory the shell
        // reports (OSC 7) or, failing that, the one read from the title or the prompt.
        terminal.FileLinks = session.VTSettings.ClassicTerminalLinks && !session.IsWindowsHost && !session.IsDevice;
        // Addresses name no file of either computer: they are links on a Windows host too, and open in the browser.
        terminal.UrlLinks = session.VTSettings.ClassicTerminalLinks && !session.IsDevice;
        terminal.DirectoryFallback = () => session.TryExtractCurrentDir();
        terminal.FileLinkClicked += Vt_FileOpenRequested;
        ConfigureWpfTerminal(terminal, session);
        SshShellChannel sshShellChannel = session.Session.OpenShellChannel(initialCommand.Command, "xterm", ExtendedDataMode.Normal, utf8Tty: !terminal.ByteOrientedLineEditing);
        sshShellChannel.ExtendedDataMode = ExtendedDataMode.Merge;
        terminal.DataEntered += (WpfTerminal source, byte[] input, TerminalInputKind kind) => HandleTerminalInput(source, input);
        terminal.TerminalSizeChanged += (WpfTerminal source, int columns, int rows) => terminalEmulatorControl1_TerminalSizeChanged(source, columns, rows);
        terminal.Tag = new TerminalTag
        {
            Channel = sshShellChannel,
            Session = session
        };
        session.AttachChannelToControl(terminal, sshShellChannel, initialCommand.Command != null, initialCommand.TabKeptAfterExit);
        if (initialCommand.Echo && !string.IsNullOrEmpty(initialCommand.Command))
        {
            terminal.ProcessOutput(initialCommand.Command + "\r\n");
        }
        return terminal;
    }

    // The shortcuts of the window in a WPF terminal (what ctl_KeyDown of the WinForms terminal did).
    private void WpfTerminal_ShortcutKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        WpfTerminal terminal = sender as WpfTerminal;
        System.Windows.Input.Key key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        System.Windows.Input.ModifierKeys modifiers = e.KeyboardDevice.Modifiers;
        bool control = (modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
        bool alt = (modifiers & System.Windows.Input.ModifierKeys.Alt) != 0;
        bool shift = (modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
        if (Settings.UseCtrlShortcuts)
        {
            if (control && !alt && !shift && key == System.Windows.Input.Key.W)
            {
                ActiveSession?.CloseTabPageForControl(terminal);
                e.Handled = true;
                return;
            }
            if (control && !alt && shift && (key == System.Windows.Input.Key.T || key == System.Windows.Input.Key.N))
            {
                ActiveSession?.CreateNewTerminalPage();
                e.Handled = true;
                return;
            }
        }
        if (Settings.InterceptCtrlClipboardShortcuts && control && !alt && !shift && !(terminal?.EditsLocally ?? false))
        {
            switch (key)
            {
                case System.Windows.Input.Key.C:
                case System.Windows.Input.Key.X:
                    terminal?.CopySelection();
                    e.Handled = true;
                    return;
                case System.Windows.Input.Key.V:
                    terminal?.Paste();
                    e.Handled = true;
                    return;
            }
        }
        if (!control && alt && !shift && key == System.Windows.Input.Key.Return)
        {
            FullScreenMode = !FullScreenMode;
            e.Handled = true;
        }
    }

    // The scroll bar in Auto mode and the headers of the minimalistic mode follow the mouse at the edges of a WPF terminal, as for a WinForms one.
    private void WpfTerminal_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!(sender is WpfTerminal terminal) || e.LeftButton == System.Windows.Input.MouseButtonState.Pressed || e.RightButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            return;
        }
        System.Windows.Point point = e.GetPosition(terminal);
        ScreenEdgeUtils.EdgeFlags edgeFlags = ScreenEdgeUtils.EdgeFlags.None;
        if (point.X < EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Left;
        }
        if (point.Y < EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Top;
        }
        if (point.X > terminal.ActualWidth - EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Right;
        }
        if (point.Y > terminal.ActualHeight - EdgeMargin)
        {
            edgeFlags |= ScreenEdgeUtils.EdgeFlags.Bottom;
        }
        switch (Settings.VerticalScrollbarMode)
        {
            case GlobalSettings.ScrollbarMode.Show:
                terminal.ScrollBarVisible = true;
                break;
            case GlobalSettings.ScrollbarMode.Hide:
                terminal.ScrollBarVisible = false;
                break;
            case GlobalSettings.ScrollbarMode.Auto:
                terminal.ScrollBarVisible = (edgeFlags & ScreenEdgeUtils.EdgeFlags.Right) != 0;
                break;
        }
        UpdateMinimalisticModeVisibility(edgeFlags);
    }

    private void PasteSpecial(PasteMode mode)
    {
        MenuTerminal?.PasteSpecial(mode);
    }

    private void Vt_FileOpenRequested(object sender, OpenFileEventArgs e)
    {
        try
        {
            MenuCommandHandlers.CreateNewEditorTab(ActiveSession, e.Path, new TextDocument.TextPosition(e.Column.GetValueOrDefault(), e.Line.GetValueOrDefault()), e.ColumnUnit);
        }
        catch (Exception exception)
        {
            MessageBoxes.Exception(exception);
        }
    }

    private void DeviceTab_OpenFileRequested(object sender, OpenFileEventArgs e)
    {
        try
        {
            // The path is one that the device printed (and that exists here). Starting it through the shell runs a .js in the Windows
            // Script Host, a .py with the Python launcher, a .bat, a .exe: only addresses, folders and documents go that way, the
            // rest is shown as text.
            bool isDirectory = Directory.Exists(e.Path);
            LocalLinkAction action = LocalLinkPolicy.Decide(e.Path, isDirectory, File.Exists(e.Path));
            // A device terminal cannot tell this computer from another Windows machine on the other end: a local path is opened
            // only after the user has said yes (an address goes to the browser without a question).
            string question = LocalLinkPolicy.ConfirmationText(e.Path, action, isDirectory);
            if (question != null && !MessageBoxes.Ask(question))
            {
                return;
            }
            switch (action)
            {
                case LocalLinkAction.OpenWithShell:
                    Process.Start(new ProcessStartInfo(e.Path)
                    {
                        UseShellExecute = true
                    });
                    break;
                case LocalLinkAction.OpenInNotepad:
                    // By the full name, not through the shell: a notepad.exe next to the file or in the current directory is not looked for.
                    Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"), "\"" + e.Path + "\"")
                    {
                        UseShellExecute = false
                    });
                    break;
            }
        }
        catch (Exception exception)
        {
            MessageBoxes.Exception(exception);
        }
    }

    private void MainWindowController_VirtualTerminalPopupRequested(object sender, CompletionPopupRequest e)
    {
        _VirtualTerminalPopup.Placement = PlacementMode.Custom;
        _VirtualTerminalPopup.PlacementTarget = (UIElement)_Window;
        // The popup window is shared: the list it showed before belongs to a completion that is over now.
        (((FrameworkElement)_VirtualTerminalPopup).DataContext as SuggestionPopupController)?.Detach();
        SuggestionPopupController suggestionPopupController = new SuggestionPopupController(this, e, _VirtualTerminalPopup);
        ((FrameworkElement)_VirtualTerminalPopup).DataContext = suggestionPopupController;
        _VirtualTerminalPopup.CustomPopupPlacementCallback = suggestionPopupController.PlacePopup;
        _VirtualTerminalPopup.IsOpen = true;
        suggestionPopupController.ItemSelected += (CompletionItem ba2, VirtualKey isEnter) =>
        {
            suggestionPopupController.Close();
            FocusMainControlDelayed(null);
        };
        e.Popup = suggestionPopupController;
    }

    private void ApplyTerminalSettings(WpfTerminal terminal, FontSpec font)
    {
        terminal.ApplySettings(Settings, font);
    }

    public void CloseSession(SessionWrapper session)
    {
        AllSessions.Remove(session);
        if (AllSessions.Count((SessionWrapper sessionWrapper) => !sessionWrapper.IsPlaceholder) == 0)
        {
            OnLastSessionClosed?.Invoke();
        }
        else
        {
            Dispatcher.BeginInvoke((Delegate)(Action)(() =>
            {
                int firstPseudoPage = FirstPseudoPage;
                if (ActiveSessionIndex >= firstPseudoPage || ActiveSessionIndex < 0)
                {
                    ActiveSessionIndex = Math.Max(0, firstPseudoPage - 1);
                }
            }), DispatcherPriority.ContextIdle, new object[0]);
        }
        session.Dispose();
    }

    private void terminalEmulatorControl1_TerminalSizeChanged(ITerminalSurface sender, int newWidth, int newHeight)
    {
        TerminalTag tag = sender.Tag as TerminalTag;
        if (tag?.Channel == null || tag.ShellOpenFailed)
        {
            return;
        }
        try
        {
            tag.Channel.ResizePty(newWidth, newHeight);
        }
        catch (Exception exception) when (IsConnectionGoneError(tag, exception))
        {
            // The channel is gone with a lost connection: the reconnect prompt deals with it, a resize must not crash the window.
        }
    }

    /// <summary>
    /// Whether an exception from writing to the terminal channel only says that the connection is gone. SSH.NET throws
    /// SshConnectionException (not an IOException) in the short window between the real break and the moment the
    /// channels are marked closed, so the channel flags cannot be relied on alone.
    /// </summary>
    private static bool IsConnectionGoneError(TerminalTag tag, Exception exception)
    {
        return IsConnectionGoneError(tag, tag.Channel, exception);
    }

    /// <summary>
    /// The same for a write that was held back and went to <paramref name="channel"/>, which may no longer be the terminal's
    /// channel by now (a reconnect replaces it).
    /// </summary>
    private static bool IsConnectionGoneError(TerminalTag tag, SshShellChannel channel, Exception exception)
    {
        if (exception is Renci.SshNet.Common.SshConnectionException || exception is ObjectDisposedException)
        {
            return true;
        }
        return channel.IsDisposed || channel.ClosedByConnectionLoss || channel.IsEof || (tag.Session?.Session?.IsConnectionClosed ?? false);
    }

    private void HandleTerminalInput(ITerminalSurface terminal, byte[] input)
    {
        TerminalTag tag = (TerminalTag)terminal.Tag;
        if (tag.ShellOpenFailed)
        {
            // The shell could not be reopened after a reconnect: this key press is the retry. The input comes on the thread of the
            // input dispatcher; the retry works on the tab and its terminal, which belong to the UI thread.
            BeginInvoke(() => tag.Session?.RetryShell(terminal));
            return;
        }
        if (tag.Writes.IsBusy)
        {
            // A command that the program typed in (Run, Install ...) is still on its way into the channel: this key goes behind
            // it, so the keys and the command arrive in the order they were given. That write runs on a thread of the pool, so
            // it reports its own errors.
            SshShellChannel heldChannel = tag.Channel;
            tag.Writes.Post(delegate
            {
                try
                {
                    heldChannel.Input.Write(input, 0, input.Length);
                }
                catch (Exception exception)
                {
                    if (!IsConnectionGoneError(tag, heldChannel, exception))
                    {
                        BeginInvoke(() => MessageBoxes.Exception(exception));
                    }
                }
            });
            return;
        }
        try
        {
            tag.Channel.Input.Write(input, 0, input.Length);
        }
        catch (Exception exception) when (IsConnectionGoneError(tag, exception))
        {
            // Typing into a tab whose connection is gone (the reconnect prompt is showing): the input is dropped.
        }
    }

    /// <summary>
    /// Hides the menu and the tab headers while the mouse is away from the window edges, and brings them back
    /// when it is near the edge they are docked to. The same rules drive SSH and device (COM/TCP) terminals.
    /// </summary>
    private void UpdateMinimalisticModeVisibility(ScreenEdgeUtils.EdgeFlags edgeFlags)
    {
        if (MinimalisticMode)
        {
            MainMenuVisibility = BoolToVisibility((edgeFlags & ScreenEdgeUtils.EdgeFlags.Top) != 0);
            HideTabHeaders = !IsNearRelatedEdge(Settings.TabHeaderOrientation, edgeFlags);
            HideHeadersAnyway = !IsNearRelatedEdge(Settings.SessionHeaderOrientation, edgeFlags);
        }
        else
        {
            MainMenuVisibility = BoolToVisibility(v: true);
            HideTabHeaders = false;
            HideHeadersAnyway = false;
        }
    }

    private static Visibility BoolToVisibility(bool v)
    {
        if (v)
        {
            return Visibility.Visible;
        }
        return Visibility.Collapsed;
    }

    private bool IsNearRelatedEdge(HeaderOrientation orientation, ScreenEdgeUtils.EdgeFlags edges)
    {
        return orientation switch
        {
            HeaderOrientation.Top => (edges & ScreenEdgeUtils.EdgeFlags.Top) != 0,
            HeaderOrientation.Left => (edges & ScreenEdgeUtils.EdgeFlags.Left) != 0,
            HeaderOrientation.Right => (edges & ScreenEdgeUtils.EdgeFlags.Right) != 0,
            HeaderOrientation.Bottom => (edges & ScreenEdgeUtils.EdgeFlags.Bottom) != 0,
            _ => false,
        };
    }

    public void LoadConnectionList()
    {
        if (NewConnectionController == null)
        {
            CommonGUIPreferences commonGUIPreferences = GuiPreferencesStore.Current;
            // COM ports and saved raw TCP endpoints are offered here as well (showRawConnections), so they open as
            // tabs of this window; the update thread is what discovers the COM ports that are currently present.
            NewConnectionController = new ConnectionSelectionWindow.ControllerImpl(Dispatcher, showRawConnections: true, null, new CommonGUIPreferences
            {
                ProbeConnections = commonGUIPreferences.ProbeConnections,
                SortMode = commonGUIPreferences.SortMode,
                ShownConnections = new ShownConnectionTypes
                {
                    SSH = true,
                    RawTcp = true,
                    Serial = true
                }
            }, suppressUpdateThread: false);
            NewConnectionController.SessionCreated += NewConnectionController_SessionCreated;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("NewConnectionController"));
        }
        else
        {
            // The list is built once, when the controller is created: a connection saved or deleted since (in this window, in the
            // start window or by another copy of the program) was missing from the popup until the program was restarted.
            NewConnectionController.RefreshAll();
        }
    }

    private void NewConnectionController_SessionCreated()
    {
        BeginInvoke(() =>
        {
            DeviceTerminalSettings pendingDevice = NewConnectionController.TakePendingRawConnectionSettings();
            try
            {
                if (pendingDevice != null)
                {
                    AddDeviceSession(pendingDevice);
                }
                else
                {
                    AddSession(NewConnectionController.CreatedSession, NewConnectionController.SelectedSettings, createFirstPage: true);
                }
            }
            catch (Exception exception)
            {
                MessageBoxes.Exception(exception);
            }
            CloseNewConnectionPopup?.Invoke();
        });
    }

    public void OnActiveTabChanged(SessionWrapper session, ITabContext activeTab)
    {
        if (session == ActiveSession && _ActiveTab != activeTab)
        {
            if ((_ActiveTab as NormalTabContext)?.Terminal is WpfTerminal previousWpf)
            {
                previousWpf.CaretWhenUnfocused = false;
                previousWpf.LayoutSuspended = false;
            }
            if ((activeTab as NormalTabContext)?.Terminal is WpfTerminal newWpf)
            {
                newWpf.CaretWhenUnfocused = true;
                newWpf.LayoutSuspended = SuppressTerminalResizeEvents;
                newWpf.ScrollBarVisible = Settings.VerticalScrollbarMode != GlobalSettings.ScrollbarMode.Hide;
            }
            _ActiveTab = activeTab;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("RemoteFileSaveHeader"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("SaveCommandVisibility"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ReplayVisibility"));
            MenuCommandHandlers?.OnActiveTabChanged(activeTab);
            _VirtualTerminalPopup.IsOpen = false;
            FocusMainControlDelayed(activeTab);
        }
    }

    private void FocusMainControlDelayed(ITabContext activeTab)
    {
        if (activeTab == null)
        {
            activeTab = ActiveSession?.ActiveTab;
        }
        if (activeTab == null)
        {
            return;
        }
        Dispatcher.BeginInvoke((Delegate)(Action)(() =>
        {
            if (activeTab?.Control != null)
            {
                FocusManager.GetFocusedElement((DependencyObject)_Window);
                FocusManager.SetFocusedElement((DependencyObject)_Window, (IInputElement)activeTab.Control);
            }
            activeTab?.FocusMainControl();
            try
            {
                ((activeTab as NormalTabContext)?.Terminal as WpfSmartTerminal)?.Start();
            }
            catch
            {
            }
        }), DispatcherPriority.ContextIdle, new object[0]);
    }

    public void Dispose()
    {
        StopMcpServer(interruptCommands: false);
        if (_McpHost != null)
        {
            _McpHost.ActivityChanged -= OnMcpActivityChanged;
            _McpHost.Dispose();
            _McpHost = null;
        }
        SessionWrapper[] items = AllSessions.ToArray();
        List<System.Threading.Tasks.Task> cleanups = new List<System.Threading.Tasks.Task>();
        foreach (SessionWrapper sessionWrapper in items)
        {
            if (!sessionWrapper.IsPlaceholder)
            {
                cleanups.Add(sessionWrapper.Shutdown());
            }
        }
        // The sessions clean their devices up side by side, and the window waits for them together: a connection that went away without
        // a word costs the wait of one session, not of each one in turn. A device that answers is cleaned up in moments.
        BoundedWork.WaitAll(cleanups, SessionWrapper.CleanupLimit + TimeSpan.FromSeconds(2));
        _Worker.Dispose();
        NewConnectionController?.Dispose();
        ToolStrip?.Dispose();
    }

    public System.Windows.Point PointFromScreen(System.Windows.Point point)
    {
        return _Window.PointFromScreen(point);
    }
}
