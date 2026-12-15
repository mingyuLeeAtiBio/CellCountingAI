using System.Windows;
using System.Windows.Input;
using CellCounting.Models;

namespace CellCounting.Views;

/// <summary>라벨링 단축키 안내 팝업. 클래스 번호는 현재 프로젝트의 클래스 목록에서 만든다.</summary>
public partial class ShortcutHelpWindow : Window
{
    public sealed record Row(string Key, string Text);

    public ShortcutHelpWindow(IEnumerable<LabelClass> classes)
    {
        InitializeComponent();
        var classKeys = classes.OrderBy(c => c.Id).Where(c => c.Id is >= 0 and < 9)
            .Select(c => new Row((c.Id + 1).ToString(), $"'{c.Name}' 로 판정하고 다음 미확정 박스로 이동")).ToList();

        GalleryKeys.ItemsSource = new List<Row>(classKeys)
        {
            new("Tab", "다음 박스. 마지막 박스에서는 다음 프레임의 첫 박스로"),
            new("Shift + Tab", "이전 박스. 첫 박스에서는 이전 프레임의 마지막 박스로"),
            new("← → ↑ ↓", "갤러리 안에서 이동"),
            new("0 또는 Backspace", "미확정으로 되돌리기"),
            new("Delete", "박스 삭제 (세포가 아닌 것)"),
            new("Ctrl + Z", "되돌리기 (판정, 삭제, 예측 확정)"),
            new("더블클릭", "이미지에서 그 세포를 확대해서 보기"),
        };
        FrameKeys.ItemsSource = new List<Row>
        {
            new("D / A", "다음 / 이전 프레임"),
            new("Space", "프레임 '완료' 표시 후 다음 프레임"),
            new("C", "후보 박스 제안 (모델 없이, 미확정으로 추가)"),
            new("P", "모델 자동 라벨 (추론 탭에서 모델을 불러온 경우)"),
            new("Enter", "모델이 제안한 클래스를 한꺼번에 확정 (미확정 박스는 제외)"),
            new("F1", "이 도움말"),
        };
        CanvasKeys.ItemsSource = new List<Row>
        {
            new("드래그", "새 박스 그리기 (현재 클래스로)"),
            new("클릭", "박스 선택 (갤러리와 연동)"),
            new("1 ~ 5", "선택한 박스의 클래스 변경 (이동 없음)"),
            new("Ctrl + 휠", "확대 / 축소"),
        };
        Legend.ItemsSource = new List<Row>
        {
            new("흰 점선", "미확정: 아직 판정하지 않은 박스. 학습 데이터로 내보내지 않습니다"),
            new("색 점선", "모델이 제안한 클래스. Enter 로 확정하기 전까지 내보내지 않습니다"),
            new("색 실선", "사람이 확정한 라벨"),
            new("흰 바깥 틀", "현재 선택한 박스"),
        };
    }

    private void Close_Executed(object sender, ExecutedRoutedEventArgs e) => Close();
}
