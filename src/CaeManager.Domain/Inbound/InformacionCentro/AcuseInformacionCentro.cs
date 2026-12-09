using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.InformacionCentro;

/// <summary>
/// Acuse de una Empresa contratista sobre una versión de un <see cref="DocumentoInformacionCentro"/> (CA-8, duda 17). Su
/// Tenant propietario es el Tenant TCE: es la prueba del titular de que entregó la información (RD 171/2004, art. 7).
///
/// <para>
/// <b>Solo lo escribe la base.</b> La fila la inserta <c>app_inbound_tec_acusar_informacion_centro</c>, una función
/// <c>SECURITY DEFINER</c> que el Tenant TEC llama desde su propio contexto y que toma de ese contexto firmado su Tenant
/// (<see cref="TenantContratistaId"/>) y su usuario (<see cref="UsuarioId"/>), nunca de un parámetro, y solo si tiene
/// Participación vigente en un contrato de acceso del Centro. El runtime no tiene <c>INSERT</c> ni <c>UPDATE</c> sobre la
/// tabla: el Tenant TCE lee sus acuses y no puede fabricarlos. Por eso este tipo no tiene constructor público ni métodos.
/// </para>
///
/// <para>
/// En la modalidad <see cref="ModalidadAcuseInformacion.Firmado"/> lleva el nombre y el cargo de quien firma; en
/// <see cref="ModalidadAcuseInformacion.Leido"/>, ninguno. <see cref="HuellaSha256"/> es la del PDF de la versión acusada.
/// </para>
/// </summary>
public class AcuseInformacionCentro : EntidadConTenant
{
    public const int LongitudMaximaFirmante = 200;

    public Guid VersionId { get; private set; }
    public Guid TenantContratistaId { get; private set; }
    public Guid UsuarioId { get; private set; }
    public ModalidadAcuseInformacion Modalidad { get; private set; }
    public string? FirmanteNombre { get; private set; }
    public string? FirmanteCargo { get; private set; }
    public string HuellaSha256 { get; private set; } = string.Empty;
    public DateTime AcusadoEnUtc { get; private set; }

    private AcuseInformacionCentro()
    {
    }
}
