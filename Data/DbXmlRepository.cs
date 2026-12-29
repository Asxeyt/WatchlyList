using System.Xml.Linq;
using KategoriSecici.Models;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Data;

/// <summary>
/// Oturum (cookie) sifreleme anahtarlarini PostgreSQL'de saklar.
/// Eski surumde anahtarlar sunucu diskindeydi; Render gibi diski silinen sunucularda
/// her yeniden baslatmada butun kullanicilarin oturumu kapaniyordu.
/// </summary>
public class DbXmlRepository : IXmlRepository
{
    private readonly IServiceScopeFactory _scopeFactory;

    public DbXmlRepository(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return db.DataProtectionKeys
            .AsNoTracking()
            .Select(x => x.Xml)
            .ToList()
            .Select(x => XElement.Parse(x))
            .ToList()
            .AsReadOnly();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.DataProtectionKeys.Add(new DataProtectionKey
        {
            FriendlyName = friendlyName,
            Xml = element.ToString(SaveOptions.DisableFormatting)
        });
        db.SaveChanges();
    }
}
