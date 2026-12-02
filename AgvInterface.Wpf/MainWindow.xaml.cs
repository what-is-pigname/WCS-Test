using System.ComponentModel;
using System.Windows;
using AgvInterface.Wpf.ViewModels;

namespace AgvInterface.Wpf
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly bool _ownsViewModel;

        public MainWindow()
            : this(new MainViewModel(), ownsViewModel: true)
        {
        }

        public MainWindow(MainViewModel viewModel, bool ownsViewModel = false)
        {
            InitializeComponent();
            _viewModel = viewModel;
            _ownsViewModel = ownsViewModel;
            DataContext = _viewModel;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_ownsViewModel && _viewModel != null)
            {
                if (_viewModel.HasActiveWorkOnClose)
                {
                    var ans = MessageBox.Show(
                        "Hệ thống đang chạy Handshake hoặc còn Session AGV chưa hoàn tất.\n" +
                        "Nếu đóng ứng dụng lúc này, các trạm PLC đang kết nối sẽ được ghi 0/10 (dừng an toàn).\n\n" +
                        "Bạn có chắc chắn muốn thoát ứng dụng không?",
                        "Xác Nhận Đóng Ứng Dụng",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (ans != MessageBoxResult.Yes)
                    {
                        e.Cancel = true;
                        return;
                    }
                }

                _viewModel.Dispose();
            }
            base.OnClosing(e);
        }
    }
}
