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
/// </summary>
public sealed class ExcepcionRequisito : EntidadBase
{
    public const int LongitudMaximaMotivo = 500;

    public const int LongitudMaximaAutorizador = 150;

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

    public string AutorizadoPorCargo { get; private set; } = string.Empty;

    /// <summary>Documento de respaldo de quien autorizó la excepción, del mismo Tenant TCE (D-23: obligatorio).</summary>
    public Guid DocumentoRespaldoId { get; private set; }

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
        var excepcion = new ExcepcionRequisito
        {
            ContratoAccesoId = contratoAccesoId,
            RequisitoId = requisito.Id,
            NivelOrigenRequisito = requisito.NivelOrigen,
            SujetoId = sujetoId,
            MarcadoPorUsuarioId = marcadoPorUsuarioId,
        };
        excepcion.Aplicar(motivo, autorizadoPorNombre, autorizadoPorCargo, documentoRespaldoId, vigenteDesde, vigenteHasta, hoy);
        return excepcion;
    }

    /// <summary>Editar (D-23). Retirar es esto mismo con <paramref name="vigenteHasta"/> = <paramref name="hoy"/>.</summary>
    public void Editar(
        string motivo, string autorizadoPorNombre, string autorizadoPorCargo, Guid documentoRespaldoId, DateOnly vigenteDesde,
        DateOnly? vigenteHasta, DateOnly hoy)
    {
        if (VigenteHasta is { } fin && fin < hoy)
            throw new InvalidOperationException("Un «No aplica» vencido no se edita: se marca otro.");
        if (vigenteDesde != VigenteDesde)
            throw new ArgumentException("El «No aplica» conserva el día en que se marcó (Q11).", nameof(vigenteDesde));
        Aplicar(motivo, autorizadoPorNombre, autorizadoPorCargo, documentoRespaldoId, vigenteDesde, vigenteHasta, hoy);
    }

    public bool EstaVigente(DateOnly dia) => VigenteDesde <= dia && (VigenteHasta is null || dia <= VigenteHasta);

    private void Aplicar(
        string motivo, string autorizadoPorNombre, string autorizadoPorCargo, Guid documentoRespaldoId, DateOnly vigenteDesde,
        DateOnly? vigenteHasta, DateOnly hoy)
    {
        var motivoLimpio = Obligatorio(motivo, LongitudMaximaMotivo, nameof(motivo), "el motivo");
        var nombre = Obligatorio(autorizadoPorNombre, LongitudMaximaAutorizador, nameof(autorizadoPorNombre), "quién lo autoriza");
        var cargo = Obligatorio(autorizadoPorCargo, LongitudMaximaAutorizador, nameof(autorizadoPorCargo), "el cargo de quien lo autoriza");
        if (documentoRespaldoId == Guid.Empty)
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
        AutorizadoPorCargo = cargo;
        DocumentoRespaldoId = documentoRespaldoId;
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
