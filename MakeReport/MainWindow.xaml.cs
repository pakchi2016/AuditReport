using System.IO;
using System.Windows;

namespace MakeReport
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            // Open a file dialog to select a CSV file
            Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog();
            openFileDialog.Filter = "フォルダ|.";
            openFileDialog.Title = "フォルダを選択してください";
            openFileDialog.FileName = "フォルダ名";
            openFileDialog.CheckFileExists = false;

            if (openFileDialog.ShowDialog() == true)
            {
                string fileName = openFileDialog.FileName ?? string.Empty;
                string parentPath = Directory.GetParent(fileName)?.FullName ?? fileName;
                FolderTextBox.Text = parentPath;

                AuditLogComboBox.Items.Clear();

                if (Directory.Exists(parentPath))
                {
                    AuditLogComboBox.Items.Add("すべて");

                    foreach (string file in Directory.GetFiles(parentPath))
                    {
                        AuditLogComboBox.Items.Add(Path.GetFileName(file));
                    }
                }
            }
        }

        private void OK_Click(object sender, RoutedEventArgs e)
        {
            string selectedFile = (string)AuditLogComboBox.SelectedItem;

            if (selectedFile == "すべて")
            {
                foreach(string file in Directory.GetFiles(FolderTextBox.Text))
                {
                    MessageBox.Show(file);
                }
            }
            else
            {
                string selectedFullPath = Path.Combine(FolderTextBox.Text, selectedFile);
                if (File.Exists(selectedFullPath))
                {
                    MessageBox.Show(selectedFullPath);
                }
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }
    }
}