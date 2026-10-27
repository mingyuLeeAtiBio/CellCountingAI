using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CellCounting.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CellCounting.ViewModels;

/// <summary>
/// 하나의 클래스에 속한 박스 목록. <see cref="ClassBinSet"/> 이 원본 컬렉션과 각 박스의 ClassId 변경을 구독해
/// 자동으로 채우고 옮긴다. (WPF ListCollectionView 라이브 필터링은 Dispatcher 지연과 내부 NullReference 문제가 있어 쓰지 않는다.)
/// 갤러리 스트립(현재 이미지의 Boxes)과 정렬 보드(프로젝트 전체 박스 목록)가 같은 클래스를 쓴다.
/// </summary>
public sealed partial class ClassBin : ObservableObject
{
    public LabelClass Class { get; }
    public ObservableCollection<BoxAnnotation> Items { get; } = [];

    [ObservableProperty] private int _count;

    public ClassBin(LabelClass cls)
    {
        Class = cls;
        Items.CollectionChanged += (_, _) => Count = Items.Count;
    }
}

/// <summary>
/// 원본 박스 컬렉션을 클래스별 <see cref="ClassBin"/> 으로 나눠 유지한다. 원본 추가/삭제와 박스의 ClassId 변경을 즉시 반영한다.
/// 원본을 복사하지 않으므로 Bin 의 항목은 원본과 같은 인스턴스다. 다 쓰면 <see cref="Dispose"/> 로 구독을 푼다.
/// </summary>
public sealed class ClassBinSet : IDisposable
{
    private readonly ObservableCollection<BoxAnnotation> _source;
    private readonly Dictionary<int, ClassBin> _byClass;
    private readonly HashSet<BoxAnnotation> _tracked = [];

    public IReadOnlyList<ClassBin> Bins { get; }

    public ClassBinSet(IEnumerable<LabelClass> classes, ObservableCollection<BoxAnnotation> source)
    {
        _source = source;
        Bins = classes.OrderBy(c => c.Id).Select(c => new ClassBin(c)).ToList();
        _byClass = Bins.ToDictionary(b => b.Class.Id);
        foreach (var b in source) Track(b);
        source.CollectionChanged += OnSourceChanged;
    }

    private ClassBin? BinOf(BoxAnnotation b) => _byClass.GetValueOrDefault(b.ClassId);

    private void Track(BoxAnnotation b)
    {
        if (!_tracked.Add(b)) return;
        b.PropertyChanged += OnBoxChanged;
        BinOf(b)?.Items.Add(b);
    }

    private void Untrack(BoxAnnotation b)
    {
        if (!_tracked.Remove(b)) return;
        b.PropertyChanged -= OnBoxChanged;
        foreach (var bin in Bins) bin.Items.Remove(b);
    }

    private void OnSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var b in _tracked.ToList()) Untrack(b);
            foreach (var b in _source) Track(b);
            return;
        }
        if (e.OldItems != null) foreach (var b in e.OldItems.OfType<BoxAnnotation>()) Untrack(b);
        if (e.NewItems != null) foreach (var b in e.NewItems.OfType<BoxAnnotation>()) Track(b);
    }

    private void OnBoxChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BoxAnnotation.ClassId) || sender is not BoxAnnotation b) return;
        var target = BinOf(b);
        foreach (var bin in Bins)
        {
            if (ReferenceEquals(bin, target)) { if (!bin.Items.Contains(b)) bin.Items.Add(b); }
            else bin.Items.Remove(b);
        }
    }

    public void Dispose()
    {
        _source.CollectionChanged -= OnSourceChanged;
        foreach (var b in _tracked.ToList()) Untrack(b);
    }
}

/// <summary>드래그앤드롭으로 박스들을 대상(<see cref="Target"/>, 보통 <see cref="LabelClass"/>)에 놓았을 때의 인수.</summary>
public sealed record BoxDropArgs(IReadOnlyList<BoxAnnotation> Boxes, object? Target);
