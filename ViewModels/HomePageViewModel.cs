using KategoriSecici.Models;
using KategoriSecici.Services;

namespace KategoriSecici.ViewModels;

public class HomePageViewModel
{
    public string Lang { get; set; } = "tr";
    public bool IsAuthenticated { get; set; }
    public List<HomeCard> Hero { get; set; } = new();
    public Dictionary<MedyaKategori, List<HomeCard>> Popular { get; set; } = new();
    public List<HomeCard> NewGames { get; set; } = new();
    public List<HomeCard> ForYou { get; set; } = new();
    public List<HomeRow> BecauseRows { get; set; } = new();
    public bool HasRatings { get; set; }
    public HashSet<long> InListIds { get; set; } = new();
}
