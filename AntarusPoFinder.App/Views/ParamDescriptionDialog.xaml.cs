using System.Windows;

namespace AntarusPoFinder.App.Views;

/// <summary>Длинная история читается с прокруткой и копируется целиком, независимо от высоты строки таблицы.</summary>
public partial class ParamDescriptionDialog : Window
{
    public string Description => DescriptionInput.Text;

    public ParamDescriptionDialog(string parameter, string description, bool isReadOnly)
    {
        InitializeComponent();
        ParameterText.Text = parameter;
        DescriptionInput.Text = description;
        DescriptionInput.IsReadOnly = isReadOnly;
        ApplyBtn.Visibility = isReadOnly ? Visibility.Collapsed : Visibility.Visible;
        CancelBtn.Content = isReadOnly ? "Закрыть" : "Отмена";
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
