using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private Label permissionsFolder, permissionsStatus;
        private CheckBox allowFolderReads, allowFolderEdits, approveChatProjectActions, allowPcNameSearch;
        private ChatFolderPermissionStore folderPermissionStore;
        private bool loadingFolderPermissions;

        private TabPage BuildPermissionsPage()
        {
            var page = new TabPage("Permissions") { BackColor = PanelColor, AutoScroll = true };
            var content = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, BackColor = PanelColor, Padding = new Padding(24, 20, 20, 20)
            };
            page.Controls.Add(content);

            var title = AddModelLabel(content, "File permissions", TextColor);
            title.Font = LocalBrand.HeadingFont(19f);
            AddModelLabel(content, "Choose which file actions Local AI can approve automatically in this project.", MutedColor);
            permissionsFolder = AddModelLabel(content, folder, AccentColor);
            permissionsFolder.AccessibleName = "Folder covered by automatic file approvals";
            approveChatProjectActions = AddModelCheckBox(content, "Approve all project file actions for this chat");
            approveChatProjectActions.CheckedChanged += delegate
            {
                if (loadingFolderPermissions || closing) return;
                if (approveChatProjectActions.Checked && MessageBox.Show(this,
                    "Allow Local AI to read, create, and edit ordinary project files without asking in this chat?",
                    "Approve project file actions", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    SetChatProjectApproval(false);
                    return;
                }
                ApplyFolderPermissions();
                RefreshFolderPermissionControls();
                MarkPhoneChatDirty();
                if (!approveChatProjectActions.Checked) SavePhoneChatForClose();
            };
            AddModelLabel(content, "This switch stays with this chat when you pause and reopen it. It includes project file edits.", MutedColor);
            allowFolderReads = AddModelCheckBox(content, "Automatically approve routine searches and file reads");
            allowFolderEdits = AddModelCheckBox(content, "Approve file creation and edits in this folder");
            allowFolderReads.CheckedChanged += delegate { SaveFolderPermissions(); };
            allowFolderEdits.CheckedChanged += delegate { SaveFolderPermissions(); };

            AddModelLabel(content, "Searches and reads cover this project and files or folders attached to the task.", MutedColor);
            var attachFolder = MakeButton("Attach search folder", 155, false);
            attachFolder.Click += delegate
            {
                if (updating) return;
                using (var picker = new FolderBrowserDialog { Description = "Choose a folder to attach for this task.", SelectedPath = folder, ShowNewFolderButton = false })
                {
                    if (picker.ShowDialog(this) != DialogResult.OK) return;
                    AddAttachments(new[] { picker.SelectedPath });
                    var tabs = page.Parent as TabControl;
                    if (tabs != null) tabs.SelectedIndex = 0;
                }
            };
            content.Controls.Add(attachFolder);
            AddModelLabel(content, "Attach another folder to search it. Other commands and desktop actions ask for review.", MutedColor);
            allowPcNameSearch = AddModelCheckBox(content, "Search this PC by name");
            AddModelLabel(content, "Lets this project find file and folder names on local fixed drives. File contents still use project permissions.", MutedColor);
            allowPcNameSearch.CheckedChanged += delegate { SavePcNameSearch(); };
            permissionsStatus = AddModelLabel(content, "", MutedColor);
            return page;
        }

        private void ApplyFolderPermissions()
        {
            if (session != null && !closing)
            {
                try
                {
                    session.SetFolderPermissions(allowFolderReads.Checked, allowFolderEdits.Checked, approveChatProjectActions.Checked);
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is UnauthorizedAccessException) && !(error is InvalidOperationException)) throw;
                    SetChatProjectApproval(session.ChatProjectApproval);
                    permissionsStatus.Text = "Could not save the chat approval. The switch is off in this window. " + error.Message;
                    ChatErrorLog.Record(root, "Permission settings", error.Message);
                }
            }
        }

        private void SetChatProjectApproval(bool approved)
        {
            loadingFolderPermissions = true;
            try { approveChatProjectActions.Checked = approved; }
            finally { loadingFolderPermissions = false; }
        }

        private void LoadFolderPermissions()
        {
            if (permissionsFolder == null) return;
            permissionsFolder.Text = folder;
            folderPermissionStore = new ChatFolderPermissionStore(root, folder);
            bool reads = false, edits = false;
            try
            {
                folderPermissionStore.Load(out reads, out edits);
                permissionsStatus.Text = "Choices are saved for this project, including after restarts and model changes.";
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is InvalidDataException) && !(error is UnauthorizedAccessException)) throw;
                permissionsStatus.Text = "Could not read saved permissions. Automatic approvals are off.";
                ChatErrorLog.Record(root, "Permission settings", error.Message);
            }
            loadingFolderPermissions = true;
            try
            {
                allowFolderReads.Checked = reads;
                allowFolderEdits.Checked = edits;
                allowPcNameSearch.Checked = folderPermissionStore.ReadNameSearchGrant() != null;
            }
            finally { loadingFolderPermissions = false; }
        }

        private void SaveFolderPermissions()
        {
            if (loadingFolderPermissions || folderPermissionStore == null || session == null || closing) return;
            try
            {
                folderPermissionStore.Save(allowFolderReads.Checked, allowFolderEdits.Checked);
                permissionsStatus.Text = "Saved for this project.";
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                ChatErrorLog.Record(root, "Permission settings", error.Message);
                LoadFolderPermissions();
                permissionsStatus.Text = "Could not save permissions. The saved choices are shown.";
            }
            ApplyFolderPermissions();
        }

        private void RefreshFolderPermissionControls()
        {
            if (allowFolderEdits == null) return;
            bool available = session != null && session.CanEnableFolderPermissions;
            approveChatProjectActions.Enabled = available && !updating;
            allowFolderReads.Enabled = available && !approveChatProjectActions.Checked;
            allowFolderEdits.Enabled = available && !approveChatProjectActions.Checked;
            allowPcNameSearch.Enabled = folderPermissionStore != null && !updating;
            hints.SetToolTip(allowFolderEdits, available ? "Applies to ordinary files in the folder above only." : "Choose a project folder to enable automatic file approvals.");
        }

        private void SavePcNameSearch()
        {
            if (loadingFolderPermissions || folderPermissionStore == null || closing) return;
            try
            {
                folderPermissionStore.SetNameSearch(allowPcNameSearch.Checked);
                permissionsStatus.Text = allowPcNameSearch.Checked ? "Name search is on for this project." : "Name search is off for this project.";
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                LoadFolderPermissions();
                permissionsStatus.Text = "Could not change PC name search. The saved choice is shown.";
                ChatErrorLog.Record(root, "Permission settings", error.Message);
            }
        }
    }
}
