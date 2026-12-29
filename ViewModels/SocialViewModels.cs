using KategoriSecici.Models;

namespace KategoriSecici.ViewModels;

public enum FriendState
{
    None,
    Friends,
    RequestSent,
    RequestReceived
}

public class UserCardViewModel
{
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? Bio { get; set; }
    public FriendState State { get; set; }
    public int? FriendshipId { get; set; }
}

public class FriendsViewModel
{
    public string Lang { get; set; } = "tr";
    public List<UserCardViewModel> Friends { get; set; } = new();
    public List<UserCardViewModel> Incoming { get; set; } = new();
    public List<UserCardViewModel> Outgoing { get; set; } = new();
}

public class UserSearchViewModel
{
    public string Lang { get; set; } = "tr";
    public string Query { get; set; } = string.Empty;
    public List<UserCardViewModel> Results { get; set; } = new();
}

public class ConversationViewModel
{
    public UserCardViewModel User { get; set; } = new();
    public string LastMessage { get; set; } = string.Empty;
    public bool LastMessageMine { get; set; }
    public DateTime LastAt { get; set; }
    public int Unread { get; set; }
}

public class InboxViewModel
{
    public string Lang { get; set; } = "tr";
    public List<ConversationViewModel> Conversations { get; set; } = new();
    public List<UserCardViewModel> FriendsWithoutChat { get; set; } = new();
}

public class ChatViewModel
{
    public string Lang { get; set; } = "tr";
    public int MyId { get; set; }
    public UserCardViewModel Other { get; set; } = new();
    public bool CanMessage { get; set; }
}

public class ProfileListGroup
{
    public MedyaKategori Kategori { get; set; }
    public List<MedyaOgesi> Items { get; set; } = new();
}
