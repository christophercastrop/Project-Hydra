using System.Text;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

/// <summary>Una zona física del Centro. No concede permisos ni acredita presencia.</summary>
public sealed class ZonaTrabajoCentro : EntidadConTenant, IVersionable
{
    public const int LongitudMaxima = 100;
    public Guid CentroId { get; private set; }
    public string Nombre { get; private set; } = string.Empty;
    public Guid Version { get; private set; } = Guid.NewGuid();
    public DateTime? RetiradaEnUtc { get; private set; }
    public Guid ModificadaPorUsuarioId { get; private set; }
    public DateTime ModificadaEnUtc { get; private set; }

    private ZonaTrabajoCentro() { }

    public ZonaTrabajoCentro(Guid centroId, string nombre, Guid actor, DateTime ahoraUtc)
    {
        if (centroId == Guid.Empty)
            throw new ArgumentException("Falta el Centro.", nameof(centroId));
        CentroId = centroId;
        Renombrar(nombre, actor, ahoraUtc);
    }

    public void Renombrar(string nombre, Guid actor, DateTime ahoraUtc)
    {
        if (string.IsNullOrWhiteSpace(nombre) || nombre.Length > LongitudMaxima || nombre.Any(char.IsControl))
            throw new ArgumentException("Escribe un nombre de zona de hasta 100 caracteres.", nameof(nombre));
        var limpio = string.Join(' ', nombre.Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (limpio.Length is 0 or > LongitudMaxima || limpio == Nombre)
            throw new ArgumentException("Revisa el nombre de la zona.", nameof(nombre));
        Registrar(actor, ahoraUtc);
        Nombre = limpio;
    }

    public void Retirar(Guid actor, DateTime ahoraUtc)
    {
        Registrar(actor, ahoraUtc);
        RetiradaEnUtc = ahoraUtc;
    }

    private void Registrar(Guid actor, DateTime ahoraUtc)
    {
        if (RetiradaEnUtc.HasValue || actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < ModificadaEnUtc)
            throw new InvalidOperationException("No se puede modificar la zona.");
        ModificadaPorUsuarioId = actor;
        ModificadaEnUtc = ahoraUtc;
        Version = Guid.NewGuid();
    }
}
