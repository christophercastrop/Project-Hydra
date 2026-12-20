using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>Propuesta local del Tenant TEC. No implica entrega al Tenant TCE ni alta de una Participación.</summary>
public sealed class PropuestaSubcontratacionTec : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid TenantTceId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid CentroId { get; private set; }
    public Guid EmpresaPropiaId { get; private set; }
    public Guid EmpresaPropuestaId { get; private set; }
    public string IdentificacionFiscal { get; private set; } = string.Empty;
    public string ContactoNombre { get; private set; } = string.Empty;
    public string ContactoCorreo { get; private set; } = string.Empty;
    public DateOnly FechaAltaSolicitada { get; private set; }
    public Guid PropuestaPorUsuarioId { get; private set; }
    public DateTime PropuestaEnUtc { get; private set; }
    public Guid? RetiradaPorUsuarioId { get; private set; }
    public DateTime? RetiradaEnUtc { get; private set; }

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(IdentificacionFiscal), nameof(ContactoNombre), nameof(ContactoCorreo)];

    private PropuestaSubcontratacionTec() { }

    public PropuestaSubcontratacionTec(Guid tenantTceId, Guid contratoAccesoId, Guid centroId, Empresa propia,
        Empresa propuesta, string contactoNombre, string contactoCorreo, DateOnly fechaAltaSolicitada, Guid actor, DateTime ahoraUtc)
    {
        if (tenantTceId == Guid.Empty || contratoAccesoId == Guid.Empty || centroId == Guid.Empty || actor == Guid.Empty
            || ahoraUtc.Kind != DateTimeKind.Utc || fechaAltaSolicitada == DateOnly.MaxValue
            || fechaAltaSolicitada < DiaDeNegocio.De(ahoraUtc))
            throw new ArgumentException("Revisa el contrato de acceso, la fecha de alta y el usuario de la propuesta.");
        if (!propia.EsPropia || propia.EstaEliminado || propuesta.EsPropia || propuesta.EstaEliminado
            || propia.TenantId != propuesta.TenantId || propia.TenantId == tenantTceId || propia.Id == propuesta.Id
            || !ValidadorIdentificacion.EsIdentificacionFiscalValida(propia.Cif)
            || !ValidadorIdentificacion.EsIdentificacionFiscalValida(propuesta.Cif)
            || ValidadorIdentificacion.Normalizar(propia.Cif) == ValidadorIdentificacion.Normalizar(propuesta.Cif))
            throw new InvalidOperationException("Revisa la Empresa propia y la identificación fiscal de la Empresa propuesta.");
        if (string.IsNullOrWhiteSpace(contactoNombre) || string.IsNullOrWhiteSpace(contactoCorreo)
            || contactoNombre.Any(char.IsControl) || contactoCorreo.Any(char.IsControl)
            || contactoNombre.Trim().Length > ContratoAcceso.LongitudMaximaContactoNombre
            || contactoCorreo.Trim().Length > ContratoAcceso.LongitudMaximaContactoCorreo
            || !CorreoDeContacto.TieneFormatoValido(contactoCorreo.Trim()))
            throw new ArgumentException("Indica el nombre y el correo de la persona de contacto.");
        TenantTceId = tenantTceId;
        ContratoAccesoId = contratoAccesoId;
        CentroId = centroId;
        EmpresaPropiaId = propia.Id;
        EmpresaPropuestaId = propuesta.Id;
        IdentificacionFiscal = ValidadorIdentificacion.Normalizar(propuesta.Cif)!;
        ContactoNombre = contactoNombre.Trim();
        ContactoCorreo = contactoCorreo.Trim();
        FechaAltaSolicitada = fechaAltaSolicitada;
        PropuestaPorUsuarioId = actor;
        PropuestaEnUtc = ahoraUtc;
    }

    public void Retirar(Guid actor, DateTime ahoraUtc)
    {
        if (actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < PropuestaEnUtc || RetiradaEnUtc.HasValue)
            throw new InvalidOperationException("La propuesta no admite esta retirada.");
        RetiradaPorUsuarioId = actor;
        RetiradaEnUtc = ahoraUtc;
    }
}
