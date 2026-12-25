using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// «No aplica» de un requisito en un contrato de acceso del Tenant TCE (B-16; plan backend Inbound § 2.3,
/// <c>ExcepcionRequisito</c>). El Gestor CAE lo marca cuando el Tenant TCE autoriza una excepción, permanente o por un
/// periodo (Q-9, precisada por Chris).
///
/// <para>
/// <b>Invariantes.</b> Nunca sobre un requisito N1 (Q-9): lo comprueba aquí <see cref="Marcar"/> sobre
/// <see cref="RequisitoPlantilla.NivelOrigen"/>, y la base lo repite con el nivel copiado en <see cref="NivelOrigenRequisito"/>,
/// un CHECK y una FK compuesta con <c>ON UPDATE CASCADE</c> hacia el requisito: subir a N1 un requisito con un «No aplica»
/// propaga el nivel, el CHECK lo rechaza y la edición no se guarda. Exige motivo, quién lo autoriza (nombre y cargo) y el
/// documento de respaldo, obligatorio para guardar (D-23; DECISION_LOG 2026-11-14 y tarjeta 19). La vigencia va desde un día
/// y, si no es permanente, hasta otro no anterior.
/// </para>
///
/// <para>
/// <b>Retirar es Editar con fin hoy (D-23)</b>: no hay estado Retirada ni borrado; vigente o vencida se lee de las fechas.
/// Qué requisitos alcanzan a un contrato (las capas) lo resuelve <see cref="ResolucionRequisitosPorCapas"/> (B-15): un «No
/// aplica» vigente quita a su sujeto, o a todos si no lo indica, el nivel del requisito al que apunta, y solo ese.
/// </para>
///
/// <para>
/// <b>Lo decidido en el alta del contrato (Chris, 2026-12-24).</b> Al dar de alta el contrato, dejar de exigir un requisito
/// pide solo motivo y quién lo autoriza (<see cref="MarcarEnElAlta"/>): el cargo y el documento de respaldo quedan nulos
/// hasta que alguien los complete con <see cref="Editar"/>. Fuera del alta siguen siendo obligatorios (D-23), y uno que ya
/// los tiene no los pierde. Los requisitos N1 no se dejan de exigir por ninguna de las dos vías.
/// </para>
/// </summary>
public sealed class ExcepcionRequisito : EntidadBase
{
    public const int LongitudMaximaMotivo = 500;

    public const int LongitudMaximaAutorizador = 150;

    /// <summary>
    /// Lo que se guarda como cargo cuando no hay respaldo, con <see cref="Guid.Empty"/> como documento. Las columnas no admiten
    /// nulo, para que una versión anterior de la aplicación pueda leer la fila.
    /// </summary>
    public const string CargoSinIndicar = "Sin indicar";

    private string _autorizadoPorCargo = CargoSinIndicar;

    private Guid? _documentoRespaldoId = Guid.Empty;

    public Guid ContratoAccesoId { get; private set; }

    public Guid RequisitoId { get; private set; }

    /// <summary>
    /// Copia del <see cref="RequisitoPlantilla.NivelOrigen"/> al marcar, que la FK compuesta mantiene al día: es lo que deja
    /// a la base repetir «nunca en N1» con un CHECK.
    /// </summary>
    public NivelExigencia NivelOrigenRequisito { get; private set; }

    /// <summary>
    /// Trabajador o vehículo o máquina concreto al que alcanza, o nulo si alcanza a todos los del contrato (o a la Empresa
    /// contratista en un requisito de Empresa). Sin FK: el sujeto puede ser de otro Tenant, como <c>TenantOrigenId</c>.
    /// </summary>
    public Guid? SujetoId { get; private set; }

    public string Motivo { get; private set; } = string.Empty;

    public string AutorizadoPorNombre { get; private set; } = string.Empty;

    /// <summary>Nulo si no hay <see cref="DocumentoRespaldoId"/>.</summary>
    public string? AutorizadoPorCargo => DocumentoRespaldoId is null ? null : _autorizadoPorCargo;

    /// <summary>
    /// Documento de respaldo de quien autorizó la excepción, del mismo Tenant TCE (D-23). Nulo solo en la decidida al dar de
    /// alta el contrato y aún sin completar. En la base ese caso se guarda como el Guid vacío, no como nulo: una consulta
    /// SQL sobre la columna tiene que buscar el Guid vacío.
    /// </summary>
    public Guid? DocumentoRespaldoId => _documentoRespaldoId == Guid.Empty ? null : _documentoRespaldoId;

    public Guid MarcadoPorUsuarioId { get; private set; }

    public DateOnly VigenteDesde { get; private set; }

    /// <summary>Último día en que vale, o nulo si es permanente.</summary>
    public DateOnly? VigenteHasta { get; private set; }

    private ExcepcionRequisito()
    {
    }

    public static ExcepcionRequisito Marcar(
        Guid contratoAccesoId, RequisitoPlantilla requisito, Guid? sujetoId, string motivo, string autorizadoPorNombre,
        string autorizadoPorCargo, Guid documentoRespaldoId, Guid marcadoPorUsuarioId, DateOnly vigenteDesde,
        DateOnly? vigenteHasta, DateOnly hoy)
    {
        var excepcion = Nueva(contratoAccesoId, requisito, sujetoId, marcadoPorUsuarioId, vigenteDesde, hoy);
        excepcion.Aplicar(motivo, autorizadoPorNombre, autorizadoPorCargo, documentoRespaldoId, vigenteDesde, vigenteHasta, hoy,
            exigeRespaldo: true);
        return excepcion;
    }

    /// <summary>
    /// La que se decide al dar de alta el contrato: para todos los sujetos del requisito, desde hoy, con motivo y quién lo
    /// autoriza. Sin cargo ni documento de respaldo.
    /// </summary>
    public static ExcepcionRequisito MarcarEnElAlta(
        Guid contratoAccesoId, RequisitoPlantilla requisito, string motivo, string autorizadoPorNombre, Guid marcadoPorUsuarioId,
        DateOnly? vigenteHasta, DateOnly hoy)
    {
        var excepcion = Nueva(contratoAccesoId, requisito, sujetoId: null, marcadoPorUsuarioId, hoy, hoy);
        excepcion.Aplicar(motivo, autorizadoPorNombre, null, null, hoy, vigenteHasta, hoy, exigeRespaldo: false);
        return excepcion;
    }

    private static ExcepcionRequisito Nueva(
        Guid contratoAccesoId, RequisitoPlantilla requisito, Guid? sujetoId, Guid marcadoPorUsuarioId, DateOnly vigenteDesde,
        DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("El «No aplica» es de un contrato de acceso.", nameof(contratoAccesoId));
        if (marcadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién marca el «No aplica».", nameof(marcadoPorUsuarioId));
        if (!requisito.Activo)
            throw new InvalidOperationException("Un requisito retirado no admite «No aplica».");
        if (requisito.NivelOrigen == NivelExigencia.N1)
            throw new InvalidOperationException("Un requisito legal (N1) nunca admite «No aplica» (Q-9).");
        if (sujetoId == Guid.Empty || (sujetoId is not null && requisito.Entidad == EntidadRequisito.Empresa))
            throw new ArgumentException(
                "El sujeto concreto es un Trabajador o un vehículo o máquina; en un requisito de Empresa no se indica.", nameof(sujetoId));

        ReglaNoAplicaRequisito.ValidarDesde(vigenteDesde, hoy);
        return new ExcepcionRequisito
        {
            ContratoAccesoId = contratoAccesoId,
            RequisitoId = requisito.Id,
            NivelOrigenRequisito = requisito.NivelOrigen,
            SujetoId = sujetoId,
            MarcadoPorUsuarioId = marcadoPorUsuarioId,
        };
    }

    /// <summary>
    /// Editar (D-23). Retirar es esto mismo con <paramref name="vigenteHasta"/> = <paramref name="hoy"/>. El cargo y el documento
    /// de respaldo solo pueden seguir vacíos, los dos, en la que se decidió al dar de alta el contrato y aún no los tiene.
    /// </summary>
    public void Editar(
        string motivo, string autorizadoPorNombre, string? autorizadoPorCargo, Guid? documentoRespaldoId, DateOnly vigenteDesde,
        DateOnly? vigenteHasta, DateOnly hoy)
    {
        if (VigenteHasta is { } fin && fin < hoy)
            throw new InvalidOperationException("Un «No aplica» vencido no se edita: se marca otro.");
        if (vigenteDesde != VigenteDesde)
            throw new ArgumentException("El «No aplica» conserva el día en que se marcó (Q11).", nameof(vigenteDesde));
        var sigueSinRespaldo = DocumentoRespaldoId is null && documentoRespaldoId is null && string.IsNullOrWhiteSpace(autorizadoPorCargo);
        Aplicar(motivo, autorizadoPorNombre, autorizadoPorCargo, documentoRespaldoId, vigenteDesde, vigenteHasta, hoy,
            exigeRespaldo: !sigueSinRespaldo);
    }

    public bool EstaVigente(DateOnly dia) => VigenteDesde <= dia && (VigenteHasta is null || dia <= VigenteHasta);

    private void Aplicar(
        string motivo, string autorizadoPorNombre, string? autorizadoPorCargo, Guid? documentoRespaldoId, DateOnly vigenteDesde,
        DateOnly? vigenteHasta, DateOnly hoy, bool exigeRespaldo)
    {
        var motivoLimpio = Obligatorio(motivo, LongitudMaximaMotivo, nameof(motivo), "el motivo");
        var nombre = Obligatorio(autorizadoPorNombre, LongitudMaximaAutorizador, nameof(autorizadoPorNombre), "quién lo autoriza");
        var cargo = !exigeRespaldo ? null : Obligatorio(autorizadoPorCargo, LongitudMaximaAutorizador, nameof(autorizadoPorCargo), "el cargo de quien lo autoriza");
        if (exigeRespaldo && (documentoRespaldoId is null || documentoRespaldoId == Guid.Empty))
            throw new ArgumentException("El documento de respaldo es obligatorio (D-23).", nameof(documentoRespaldoId));
        if (vigenteHasta is { } hasta)
        {
            if (hasta < vigenteDesde)
                throw new ArgumentException("La vigencia no acaba antes de empezar.", nameof(vigenteHasta));
            if (hasta < hoy)
                throw new ArgumentException("La vigencia acaba hoy como pronto: retirar es acabarla hoy (D-23).", nameof(vigenteHasta));
        }

        Motivo = motivoLimpio;
        AutorizadoPorNombre = nombre;
        _autorizadoPorCargo = cargo ?? CargoSinIndicar;
        _documentoRespaldoId = documentoRespaldoId ?? Guid.Empty;
        VigenteDesde = vigenteDesde;
        VigenteHasta = vigenteHasta;
    }

    private static string Obligatorio(string? valor, int maximo, string parametro, string que)
    {
        if (string.IsNullOrWhiteSpace(valor))
            throw new ArgumentException($"Falta {que}.", parametro);
        var limpio = valor.Trim();
        if (limpio.Length > maximo)
            throw new ArgumentException($"Como máximo {maximo} caracteres en {que}.", parametro);
        return limpio;
    }
}
