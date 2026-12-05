using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TicketManager.ViewModels;

public class CustomerGroupViewModel : ViewModelBase
{
    public string Name { get; }
    public ObservableCollection<ProductGroupViewModel> Products { get; } = new();

    private ImageSource? _customerLogo;

    public CustomerGroupViewModel(string name)
    {
        Name = name;
        Products.CollectionChanged += OnProductsChanged;
    }

    /// <summary>客户 Logo（联网获取/缓存得到的公司官网图标）；为 null 时界面显示默认企业图标。</summary>
    public ImageSource? CustomerLogo => _customerLogo;

    /// <summary>是否已经拿到 Logo（避免重复联网）。</summary>
    public bool HasLogo => _customerLogo != null;

    /// <summary>设置 Logo 图片路径（由 CompanyLogoService 下载并缩放后的本地 PNG）。必须在 UI 线程调用。</summary>
    public void SetLogo(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 64;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            _customerLogo = bmp;
            OnPropertyChanged(nameof(CustomerLogo));
            OnPropertyChanged(nameof(HasLogo));
        }
        catch (Exception ex)
        {
            App.Log("CustomerLogo", ex);
        }
    }

    /// <summary>客户下所有产品的线索总数（产品/线索集合变化时通知界面刷新）。</summary>
    public string CountText => $"{Products.Sum(p => p.Threads.Count)} 条";

    /// <summary>默认展开（按“展开层次”设置，显示客户下的产品）。</summary>
    public bool ExpandedByDefault { get; set; } = true;

    private void OnProductsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (ProductGroupViewModel p in e.OldItems)
                p.Threads.CollectionChanged -= OnThreadsChanged;
        if (e.NewItems != null)
            foreach (ProductGroupViewModel p in e.NewItems)
                p.Threads.CollectionChanged += OnThreadsChanged;
        OnPropertyChanged(nameof(CountText));
    }

    private void OnThreadsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(CountText));
}
