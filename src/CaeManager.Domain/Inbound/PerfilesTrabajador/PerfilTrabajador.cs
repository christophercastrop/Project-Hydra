using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

/// <summary>Declaración de puesto, actividades, riesgos y convenio del Trabajador, propiedad del Tenant TEC.</summary>
public sealed class PerfilTrabajador : EntidadConTenant, IVersionable, IPropiedadesSensiblesAuditoria
{
    public const int LongitudCodigoConvenio = 14;
    public const string PatronCodigoConvenio = "^[0-9]{14}$";

    public Guid TrabajadorId { get; private set; }
    public string CodigoPuesto { get; private set; } = string.Empty;
    public string CodigoConvenio { get; private set; } = string.Empty;
    public Guid Version { get; private set; } = Guid.NewGuid();

    private string[] _codigosActividades = [];
    private string[] _codigosRiesgos = [];

    // EF escribe en los campos. Quien consulta recibe una copia que conserva las invariantes del perfil.
    public string[] CodigosActividades => [.. _codigosActividades];
    public string[] CodigosRiesgos => [.. _codigosRiesgos];

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(CodigoPuesto), nameof(CodigoConvenio), nameof(CodigosActividades), nameof(CodigosRiesgos)];

    private PerfilTrabajador()
    {
    }

    public static PerfilTrabajador Declarar(
        Guid trabajadorId, string codigoPuesto, IReadOnlyList<string> codigosActividades,
        IReadOnlyList<string> codigosRiesgos, string codigoConvenio)
    {
        if (trabajadorId == Guid.Empty)
            throw new ArgumentException("Indica el trabajador de la declaración.", nameof(trabajadorId));

        var perfil = new PerfilTrabajador { TrabajadorId = trabajadorId };
        perfil.Actualizar(codigoPuesto, codigosActividades, codigosRiesgos, codigoConvenio);
        return perfil;
    }

    public void Actualizar(
        string codigoPuesto, IReadOnlyList<string> codigosActividades, IReadOnlyList<string> codigosRiesgos,
        string codigoConvenio)
    {
        if (codigoConvenio is not { Length: LongitudCodigoConvenio } || codigoConvenio.Any(c => c is < '0' or > '9'))
            throw new ArgumentException("El código de convenio debe tener 14 dígitos.", nameof(codigoConvenio));

        // shortcut: puesto sin validar contra el catálogo global hasta IN-43a1, validar al fusionarla
        var puesto = ReglasCatalogoBase.ValidarCodigo(codigoPuesto, nameof(codigoPuesto));
        var actividades = ValidarCodigos(codigosActividades, nameof(codigosActividades));
        var riesgos = ValidarCodigos(codigosRiesgos, nameof(codigosRiesgos));

        CodigoPuesto = puesto;
        CodigoConvenio = codigoConvenio;
        _codigosActividades = actividades;
        _codigosRiesgos = riesgos;
    }

    private static string[] ValidarCodigos(IReadOnlyList<string> codigos, string parametro)
    {
        ArgumentNullException.ThrowIfNull(codigos, parametro);
        return codigos.Select(c => ReglasCatalogoBase.ValidarCodigo(c, parametro))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
