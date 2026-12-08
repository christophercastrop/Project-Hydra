using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

/// <summary>
/// Una versión de la declaración de puesto, actividades, riesgos y convenio del Trabajador, propiedad del Tenant TEC. El
/// Trabajador tiene una sola declaración (D-4) con versiones por día de inicio (<see cref="VigenteDesde"/>); la que vale un día
/// es la de inicio más reciente que no pasa de ese día.
/// <para>
/// <b>Vigencia (P-6 y D-1, decisiones del 2026-12-05 y del 2026-12-08).</b> La primera declaración vale desde hoy
/// (<see cref="Declarar"/>): no hay nada vivido que reescribir. Un cambio vale desde mañana (<see cref="Cambiar"/>): crea la
/// versión de mañana, o sustituye la de mañana si ya la había, y nunca toca una versión ya empezada. La migración
/// <c>AnadeVigenciaPerfilTrabajador</c> repite en la base una parte: la clave única por Trabajador y día, y un disparador que
/// rechaza el UPDATE de una versión ya empezada. Que un alta no empiece en un día ya vivido solo lo impide este dominio
/// (el Command es el único que da altas); la base no vigila el INSERT ni el DELETE.
/// </para>
/// </summary>
public sealed class PerfilTrabajador : EntidadConTenant, IVersionable, IPropiedadesSensiblesAuditoria
{
    public const int LongitudCodigoConvenio = 14;
    public const string PatronCodigoConvenio = "^[0-9]{14}$";

    public Guid TrabajadorId { get; private set; }

    /// <summary>Primer día de negocio (Europe/Madrid) en que vale esta versión.</summary>
    public DateOnly VigenteDesde { get; private set; }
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

    /// <summary>La primera declaración del Trabajador: vale desde <paramref name="hoy"/>.</summary>
    public static PerfilTrabajador Declarar(
        Guid trabajadorId, string codigoPuesto, IReadOnlyList<string> codigosActividades,
        IReadOnlyList<string> codigosRiesgos, string codigoConvenio, DateOnly hoy)
    {
        if (trabajadorId == Guid.Empty)
            throw new ArgumentException("Indica el trabajador de la declaración.", nameof(trabajadorId));

        var perfil = new PerfilTrabajador { TrabajadorId = trabajadorId, VigenteDesde = hoy };
        perfil.Aplicar(codigoPuesto, codigosActividades, codigosRiesgos, codigoConvenio);
        return perfil;
    }

    /// <summary>
    /// Un cambio sobre esta versión, que tiene que ser la última del Trabajador: vale desde mañana (P-6). Si esta versión aún
    /// no ha empezado (es la de mañana), la sustituye y devuelve nulo; si ya ha empezado, no la toca (D-1) y devuelve la
    /// versión nueva de mañana, que hay que dar de alta.
    /// </summary>
    public PerfilTrabajador? Cambiar(
        string codigoPuesto, IReadOnlyList<string> codigosActividades, IReadOnlyList<string> codigosRiesgos,
        string codigoConvenio, DateOnly hoy)
    {
        if (VigenteDesde > hoy)
        {
            Aplicar(codigoPuesto, codigosActividades, codigosRiesgos, codigoConvenio);
            return null;
        }

        var siguiente = new PerfilTrabajador { TrabajadorId = TrabajadorId, VigenteDesde = hoy.AddDays(1) };
        siguiente.Aplicar(codigoPuesto, codigosActividades, codigosRiesgos, codigoConvenio);
        return siguiente;
    }

    private void Aplicar(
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
