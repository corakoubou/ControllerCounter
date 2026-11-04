using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Windows.Forms;

namespace ControllerCounter
{
    public partial class Form1
    {
        private void NormalizeHistory()
        {
            bool filterWasPending = filterRefreshTimer.Enabled;
            recordTimer.Stop();
            filterRefreshTimer.Stop();
            try
            {
                if (MessageBox.Show(this,
                    "全期間の履歴から、キー・左右クリック・ホイール・移動・ドラッグがすべて0のレコードを削除します。\n" +
                    "現在の期間・アプリ・タイトルの絞り込みによらず、旧形式の履歴も対象です。\n" +
                    "入力のあるレコードと今回の累計は保持し、グラフの空白期間は引き続き補間します。\n\n正規化を実行しますか？",
                    "履歴の正規化", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                int count = historyStore.NormalizeZeroRecords();
                historyDirty = true;
                RefreshHistory();
                historyStatus.Text = "正規化が完了しました。無入力のレコードを" + count + "件削除しました。";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                historyDirty = true;
                RefreshHistory();
                MessageBox.Show(this, "正規化を完了できませんでした。一部のファイルは処理済みの可能性があります。\n" + ex.Message,
                    "履歴の正規化エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (!IsDisposed)
                {
                    recordTimer.Start();
                    if (filterWasPending) filterRefreshTimer.Start();
                }
            }
        }

        private void DeleteTitleHistory()
        {
            bool filterWasPending = filterRefreshTimer.Enabled;
            recordTimer.Stop();
            filterRefreshTimer.Stop();
            try
            {
                using (var dialog = new Form { Text = "タイトルを選んで履歴を削除", Width = 800, Height = 520,
                    StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false })
                {
                    var help = new Label { Dock = DockStyle.Top, Height = 65, Padding = new Padding(8),
                        Text = "保存済みの全期間のタイトルと、記録対象外に登録した文字列です。\nチェックした文字列に部分一致する全レコードを削除します（大文字・小文字は区別しません）。\nタイトル欄は編集でき、短い文字列に変更してまとめて削除できます。" };
                    var table = new DataGridView { Dock = DockStyle.Fill, AllowUserToAddRows = false,
                        AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
                    table.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "削除", Width = 60, AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
                    table.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "タイトル／部分一致する文字列" });
                    var titles = historyStore.RecordedTitles().Concat(viewPreferences.ExcludedTitles ?? new string[0])
                        .Concat(windowActivity.Snapshot(DateTimeOffset.Now).Select(r => r.WindowTitle))
                        .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(t => t, StringComparer.OrdinalIgnoreCase);
                    foreach (string title in titles) table.Rows.Add(false, title);
                    var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft };
                    var close = new Button { Text = "閉じる", DialogResult = DialogResult.Cancel };
                    var remove = new Button { Text = "選択した履歴を削除", AutoSize = true };
                    remove.Click += (s, e) =>
                    {
                        table.EndEdit();
                        var patterns = table.Rows.Cast<DataGridViewRow>().Where(r => object.Equals(r.Cells[0].Value, true))
                            .Select(r => Convert.ToString(r.Cells[1].Value).Trim()).Where(t => t.Length > 0).ToArray();
                        if (patterns.Length == 0)
                        {
                            MessageBox.Show(dialog, "削除するタイトルにチェックを入れてください。空欄は指定できません。");
                            return;
                        }
                        if (MessageBox.Show(dialog, "次の文字列に部分一致する履歴を全期間から削除します。未保存分も対象です。\n" +
                            "元に戻せません。今回の入力の累計と記録対象外の設定は保持します。\n\n" + string.Join("\n", patterns) +
                            "\n\n削除してよいですか？", "タイトル別の履歴削除", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                        try
                        {
                            // Clear matching pending records even if a later file cannot be replaced.
                            windowActivity.ClearTitles(patterns);
                            int count = historyStore.DeleteTitles(patterns);
                            historyDirty = true;
                            RefreshHistory();
                            historyStatus.Text = count + "件の保存済みレコードと、一致する未保存分を削除しました。";
                            dialog.Close();
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
                        {
                            historyDirty = true;
                            RefreshHistory();
                            MessageBox.Show(dialog, "削除できませんでした。一部だけ削除されている可能性があります。\n" + ex.Message,
                                "履歴削除エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    };
                    buttons.Controls.Add(close);
                    buttons.Controls.Add(remove);
                    dialog.Controls.Add(table);
                    dialog.Controls.Add(help);
                    dialog.Controls.Add(buttons);
                    dialog.CancelButton = close;
                    dialog.ShowDialog(this);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                historyDirty = true;
                RefreshHistory();
                MessageBox.Show(this, "タイトル別履歴を処理できませんでした。一部だけ削除されている可能性があります。\n" + ex.Message,
                    "履歴削除エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (!IsDisposed)
                {
                    recordTimer.Start();
                    if (filterWasPending) filterRefreshTimer.Start();
                }
            }
        }

        private void DeleteAllHistory()
        {
            // Modal dialogs pump UI messages: stop auto-save until both answers
            // are known, so confirmation cannot race with a history write.
            bool filterWasPending = filterRefreshTimer.Enabled;
            recordTimer.Stop();
            filterRefreshTimer.Stop();
            try
            {
                if (MessageBox.Show(this,
                    "保存済みの履歴をすべて削除します。期間・アプリ・作品名のフィルターに関係なく、過去の履歴全体が対象です。\n" +
                    "今回の入力数と未保存分もリセットします。表示設定は残ります。\n\n本当に削除してよいですか？",
                    "履歴削除の確認（1/2）", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                if (MessageBox.Show(this,
                    "最終確認です。すべての履歴は削除すると元に戻せません。\n\n本当に削除してよいですか？",
                    "履歴削除の最終確認（2/2）", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

                historyStore.DeleteAll();
                windowActivity.ClearPending();
                keyCount = leftClickCount = rightClickCount = wheelCount = 0;
                mouseMoveDistance = dragDistance = 0;
                historyDirty = true;
                UpdateDisplay();
                RefreshHistory();
                historyStatus.Text = "すべての履歴を削除しました。今後の操作から新しく記録します。";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                historyDirty = true;
                RefreshHistory();
                MessageBox.Show(this, "履歴をすべて削除できませんでした。一部は削除されている可能性があります。\n" + ex.Message,
                    "削除エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                // Input capture stays active; saving resumes after cancellation or deletion.
                if (!IsDisposed)
                {
                    recordTimer.Start();
                    if (filterWasPending) filterRefreshTimer.Start();
                }
            }
        }
    }
}
