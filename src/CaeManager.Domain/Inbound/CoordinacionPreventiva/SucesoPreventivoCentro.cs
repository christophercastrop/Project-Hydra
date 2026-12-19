using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

public enum TipoSucesoPreventivo
{
    Accidente = 1,
    Incidente = 2,
    Paralizacion = 3,
}

/// <summary>La lista identifica Empresas presentes en el Centro, nunca personas afectadas ni presencia en la zona.</summary>
public sealed class SucesoPreventivoCentro : EntidadConTenant, IVersionable, IPropiedadesSensiblesAuditoria
{
    private readonly List<MedidaCorrectoraCentro> _medidas = [];
    private Guid[] _empresas = [];
    private Guid[]? _presentesAlParalizar;
    public Guid CentroId { get; private set; }
    public Guid ZonaId { get; private set; }
    public TipoSucesoPreventivo Tipo { get; private set; }
    public DateTime OcurridoEnUtc { get; private set; }
    public DateTime RegistradoEnUtc { get; private set; }
    public Guid RegistradoPorUsuarioId { get; private set; }
    public Guid[] EmpresasPresentesCentro
    {
        get => _empresas.ToArray();
        private set => _empresas = value;
    }
    public Guid[]? EmpresasAlParalizar
    {
        get => _presentesAlParalizar?.ToArray();
        private set => _presentesAlParalizar = value;
    }
    public string Descripcion { get; private set; } = string.Empty;
    public DateTime? ParalizadaEnUtc { get; private set; }
    public Guid? ParalizadaPorUsuarioId { get; private set; }
    public DateTime? CerradoEnUtc { get; private set; }
    public Guid? CerradoPorUsuarioId { get; private set; }
    public Guid Version { get; private set; }
    public IReadOnlyCollection<MedidaCorrectoraCentro> Medidas => _medidas.AsReadOnly();
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(Descripcion), nameof(EmpresasPresentesCentro), nameof(EmpresasAlParalizar)];

    private SucesoPreventivoCentro() { }

    public static bool DiaConsultable(DateOnly dia) => dia != DateOnly.MinValue && dia != DateOnly.MaxValue;

    public SucesoPreventivoCentro(ZonaTrabajoCentro zona, TipoSucesoPreventivo tipo, DateTime ocurridoEnUtc,
        string descripcion, IEnumerable<Guid> empresasPresentesCentro, Guid actor, DateTime ahoraUtc)
    {
        if (zona.RetiradaEnUtc.HasValue || !Enum.IsDefined(tipo) || ocurridoEnUtc.Kind != DateTimeKind.Utc
            || !DiaConsultable(DiaDeNegocio.De(ocurridoEnUtc)) || ocurridoEnUtc > ahoraUtc || ocurridoEnUtc.Ticks % 10 != 0)
            throw new ArgumentException("Revisa la zona, el tipo de suceso y la hora.");
        CentroId = zona.CentroId;
        ZonaId = zona.Id;
        Tipo = tipo;
        Descripcion = Texto(descripcion);
        OcurridoEnUtc = ocurridoEnUtc;
        EmpresasPresentesCentro = empresasPresentesCentro.Distinct().Order().ToArray();
        if (_empresas.Contains(Guid.Empty))
            throw new ArgumentException("Falta identificar una Empresa presente en el Centro.");
        RegistradoEnUtc = ahoraUtc;
        RegistradoPorUsuarioId = actor;
        if (tipo == TipoSucesoPreventivo.Paralizacion)
            Paralizar(actor, ahoraUtc, _empresas);
        else
            Registrar(actor, ahoraUtc);
    }

    public void Paralizar(Guid actor, DateTime ahoraUtc, IEnumerable<Guid> empresas)
    {
        if (ParalizadaEnUtc.HasValue)
            throw new InvalidOperationException("Ya se registró la paralización.");
        var presentes = empresas.Distinct().Order().ToArray();
        if (presentes.Contains(Guid.Empty))
            throw new ArgumentException("Falta identificar una Empresa presente al paralizar.");
        Registrar(actor, ahoraUtc);
        EmpresasAlParalizar = presentes;
        ParalizadaEnUtc = ahoraUtc;
        ParalizadaPorUsuarioId = actor;
    }

    public Guid AnadirMedida(string medida, Guid actor, DateTime ahoraUtc)
    {
        var nueva = new MedidaCorrectoraCentro(Id, Texto(medida), actor, ahoraUtc);
        Registrar(actor, ahoraUtc);
        _medidas.Add(nueva);
        return nueva.Id;
    }

    public void ResolverMedida(Guid medidaId, string evidencia, Guid actor, DateTime ahoraUtc)
    {
        var medida = _medidas.SingleOrDefault(m => m.Id == medidaId && !m.ResueltaEnUtc.HasValue)
            ?? throw new InvalidOperationException("La medida no está pendiente.");
        var detalle = Texto(evidencia);
        Registrar(actor, ahoraUtc);
        medida.Resolver(detalle, actor, ahoraUtc);
    }

    public void Cerrar(Guid actor, DateTime ahoraUtc)
    {
        if (_medidas.Count == 0 || _medidas.Any(m => !m.ResueltaEnUtc.HasValue))
            throw new InvalidOperationException("Registra y resuelve las medidas correctoras antes del cierre.");
        Registrar(actor, ahoraUtc);
        CerradoEnUtc = ahoraUtc;
        CerradoPorUsuarioId = actor;
    }

    private void Registrar(Guid actor, DateTime ahoraUtc)
    {
        if (CerradoEnUtc.HasValue || actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc
            || ahoraUtc < RegistradoEnUtc || ahoraUtc < ParalizadaEnUtc
            || _medidas.Any(m => ahoraUtc < (m.ResueltaEnUtc ?? m.CreadaEnUtc)))
            throw new InvalidOperationException("No se puede modificar el suceso.");
        Version = Guid.NewGuid();
    }

    private static string Texto(string valor) =>
        string.IsNullOrWhiteSpace(valor) || valor.Length > 1000 || valor.Any(char.IsControl)
            ? throw new ArgumentException("Escribe un resumen operativo de hasta 1.000 caracteres sin datos personales.")
            : valor.Trim();
}
