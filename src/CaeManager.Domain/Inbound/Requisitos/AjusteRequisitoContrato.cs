using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Clase de un <see cref="AjusteRequisitoContrato"/>. Excluir un requisito no es una clase: es el «No aplica»
/// (<see cref="ExcepcionRequisito"/>). Se guarda por nombre, con un CHECK que repite la lista.
/// </summary>
public enum ClaseAjusteRequisito
{
    /// <summary>Sustituye, en ese contrato, valores de un requisito de plantilla que ya le alcanza.</summary>
    Modificar = 1,

    /// <summary>Añade al contrato un requisito que ninguna capa pide.</summary>
    Incluir = 2,
}

/// <summary>
/// Valores de un requisito de plantilla que un ajuste <see cref="ClaseAjusteRequisito.Modificar"/> sustituye en un contrato.
/// Nulo es «el del requisito»; al menos uno va informado. Una <see cref="ToleranciaDias"/> de 0 quita la tolerancia en ese
/// contrato.
/// <para>
/// <b>Cómo se combinan con los del requisito</b> (lo que lee <see cref="ResolucionRequisitosPorCapas"/>). <see cref="ModoVigencia"/> y
/// <see cref="VigenciaMeses"/> se sustituyen juntos: con un modo informado, los meses son los del ajuste (nulo si el modo no
/// es fijo), nunca los del requisito; sin modo, no hay meses. Un modo efectivo sin vencimiento no tiene tolerancia, tampoco
/// la heredada del requisito. La tolerancia efectiva vuelve a aplicar R-6 sobre el tipo de ese momento, como
/// <see cref="RequisitoPlantilla.ToleranciaEfectiva"/>.
/// </para>
/// </summary>
public sealed record ValoresModificadosRequisito(
    ModoVigenciaRequisito? ModoVigencia,
    int? VigenciaMeses,
    int? ToleranciaDias,
    bool? BloqueaAcceso);

/// <summary>
/// Los atributos del requisito que un ajuste <see cref="ClaseAjusteRequisito.Incluir"/> añade al contrato, con las mismas
/// reglas que <see cref="AtributosRequisito"/>: meses si y solo si la vigencia es fija, tolerancia con R-6, la máscara de
/// contratación solo acota requisitos de Trabajador, y el bloqueo de pago (IN-06), el criterio de validación y el ámbito del
/// documento como en un requisito de plantilla (decisión de B-15b del 2026-12-03, «Incluir» como plantilla).
/// <para>
/// A diferencia de <see cref="AtributosRequisito.BloqueaPago"/>, que es una propiedad con «no» por defecto, aquí
/// <see cref="BloqueaPago"/> y <see cref="AmbitoDocumento"/> son posicionales: quien incluye un requisito los decide siempre,
/// sin un valor por defecto que relaje el bloqueo.
/// </para>
/// </summary>
public sealed record AtributosInclusionRequisito(
    ModoVigenciaRequisito ModoVigencia,
    int? VigenciaMeses,
    int? ToleranciaDias,
    bool BloqueaAcceso,
    TiposContratacion TiposContratacion,
    bool BloqueaPago,
    string? Criterio,
    AmbitoDocumentoRequisito AmbitoDocumento);

/// <summary>
/// Ajuste por contrato y requisito del Tenant TCE (contrato de acceso § 4.1, capa 5; CA-1, aceptada el 2026-11-12): en un
/// contrato de acceso concreto, <see cref="ClaseAjusteRequisito.Modificar"/> cambia la vigencia, la tolerancia o si bloquea
/// un requisito de plantilla, e <see cref="ClaseAjusteRequisito.Incluir"/> añade uno que ninguna capa pide. Excluir es el
/// «No aplica» (<see cref="ExcepcionRequisito"/>). Cada ajuste lleva motivo, quién lo hizo (<see cref="AutorUsuarioId"/>) y
/// cuándo (<see cref="EntidadBase.CreadoEnUtc"/>).
///
/// <para>
/// <b>Invariantes.</b> Las de la vigencia, la tolerancia (R-6, <see cref="ReglaToleranciaRequisito"/>) y la máscara de
/// contratación son las de <see cref="RequisitoPlantilla"/>, y la base las repite con CHECK. Un requisito incluido es siempre
/// N3 (PB-6): es exigencia del Tenant TCE en ese contrato, nunca obligación legal; su sujeto sale del tipo de documento,
/// como en <see cref="RequisitoPlantilla.EntidadDe"/>. Un ajuste de modificación copia el nivel del requisito en
/// <see cref="NivelOrigenRequisito"/>, que una FK compuesta con <c>ON UPDATE CASCADE</c> mantiene al día como en
/// <see cref="ExcepcionRequisito"/>. Sobre un N1, un «Modificar» solo puede endurecerlo (B-15b, 2026-12-03): lo rechaza el
/// dominio al crear o editar (<see cref="ExigirQueSoloEndurezca"/>) y la resolución por capas falla cerrado al leer, también si
/// el requisito sube a N1 después o si solo esta copia dice N1.
/// </para>
///
/// <para>
/// <b>Lo que solo lleva una inclusión.</b> <see cref="BloqueaPago"/>, <see cref="AmbitoDocumento"/> y
/// <see cref="Criterio"/> son los de un requisito de plantilla (decisión de B-15b del 2026-12-03): en una inclusión el
/// bloqueo de pago y el ámbito van siempre informados y el criterio es opcional; en una modificación los tres son nulos,
/// porque <see cref="ValoresModificadosRequisito"/> no los cambia. La base lo repite con CHECK.
/// </para>
///
/// <para>
/// <b>Un solo ajuste vigente</b> de modificación por contrato y requisito, y uno de inclusión por contrato y tipo de
/// documento. «Vigente» depende del día, así que no cabe en un índice único parcial: la base lo impone con dos restricciones
/// de exclusión sobre el periodo <c>[VigenteDesde, VigenteHasta]</c> (ninguno se solapa con otro de la misma clave), y el
/// dominio no lo ve porque mira una sola fila. Como el fin es inclusivo, un ajuste retirado hoy sigue vigente hoy y el que
/// lo sustituya empieza mañana; cambiar los valores hoy es <see cref="EditarModificacion"/> o <see cref="EditarInclusion"/>.
/// </para>
///
/// <para>
/// <b>Retirar es editar con fin hoy (D-23)</b>, sin estado Retirado ni borrado (<see cref="Retirar"/>). En la resolución por
/// capas (<see cref="ResolucionRequisitosPorCapas"/>) cuentan los del contrato vigentes ese día; una modificación sobre un
/// requisito que no alcanza al contrato no lo añade.
/// </para>
///
/// <para>
/// <b>Retirar con fecha, sin borrado (B15b-5, decisión del 2026-12-05; D-1 a: lo ya vivido es inmutable).</b> La migración
/// <c>RetirarConFechaAjustesYActividadesContrato</c> lo impone ya en la base, por delante del dominio: un ajuste que aún no ha
/// empezado se anula (<see cref="AnuladoEnUtc"/>, <see cref="AnuladoPorUsuarioId"/> y <see cref="MotivoAnulacion"/>, siempre
/// juntos) y lo anulado no cambia ni cuenta, tampoco en las restricciones de exclusión; en uno ya empezado solo se mueve el fin,
/// nunca a antes de hoy, y sus valores, su motivo y su inicio no cambian, así que cambiar uno vigente es acabarlo hoy y hacer otro
/// desde mañana. Lo que dicen arriba <see cref="EditarModificacion"/>, <see cref="EditarInclusion"/> y <see cref="Retirar"/> sobre
/// editar un ajuste vigente y sobre un ajuste futuro es anterior a esa decisión: el dominio todavía no anula ni rechaza esas
/// ediciones, y la base sí.
/// </para>
/// </summary>
public sealed class AjusteRequisitoContrato : EntidadBase
{
    public const int LongitudMaximaMotivo = 500;

    public const int LongitudMaximaMotivoAnulacion = 500;

    public Guid ContratoAccesoId { get; private set; }

    public ClaseAjusteRequisito Clase { get; private set; }

    /// <summary>El requisito de plantilla que modifica; solo en <see cref="ClaseAjusteRequisito.Modificar"/>.</summary>
    public Guid? RequisitoId { get; private set; }

    /// <summary>El tipo de documento del Tenant TCE que acredita lo incluido; solo en <see cref="ClaseAjusteRequisito.Incluir"/>.</summary>
    public Guid? TipoDocumentoId { get; private set; }

    /// <summary>A qué sujeto se pide lo incluido, sacado del tipo; solo en <see cref="ClaseAjusteRequisito.Incluir"/>.</summary>
    public EntidadRequisito? Entidad { get; private set; }

    /// <summary>
    /// En una modificación, la copia del <see cref="RequisitoPlantilla.NivelOrigen"/> que mantiene la FK compuesta; en una
    /// inclusión, siempre <see cref="NivelExigencia.N3"/>.
    /// </summary>
    public NivelExigencia NivelOrigenRequisito { get; private set; }

    public ModoVigenciaRequisito? ModoVigencia { get; private set; }

    public int? VigenciaMeses { get; private set; }

    public int? ToleranciaDias { get; private set; }

    public bool? BloqueaAcceso { get; private set; }

    /// <summary>Modelos de contratación a los que se pide lo incluido; solo en <see cref="ClaseAjusteRequisito.Incluir"/>.</summary>
    public TiposContratacion? TiposContratacion { get; private set; }

    /// <summary>
    /// Si lo incluido, no acreditado, bloquea el pago (IN-06), como <see cref="RequisitoPlantilla.BloqueaPago"/>; solo en
    /// <see cref="ClaseAjusteRequisito.Incluir"/>, y ahí nunca nulo.
    /// </summary>
    public bool? BloqueaPago { get; private set; }

    /// <summary>
    /// Ámbito del documento que acredita lo incluido (CA-15 a CA-17), como <see cref="RequisitoPlantilla.AmbitoDocumento"/>;
    /// solo en <see cref="ClaseAjusteRequisito.Incluir"/>, y ahí nunca nulo.
    /// </summary>
    public AmbitoDocumentoRequisito? AmbitoDocumento { get; private set; }

    /// <summary>
    /// Criterio de validación de lo incluido, como <see cref="RequisitoPlantilla.Criterio"/> (opcional, sin espacios sobrantes
    /// y nulo si va en blanco); solo en <see cref="ClaseAjusteRequisito.Incluir"/>.
    /// </summary>
    public string? Criterio { get; private set; }

    public string Motivo { get; private set; } = string.Empty;

    public Guid AutorUsuarioId { get; private set; }

    public DateOnly VigenteDesde { get; private set; }

    /// <summary>Último día en que vale, o nulo si no tiene fin.</summary>
    public DateOnly? VigenteHasta { get; private set; }

    /// <summary>Cuándo se anuló un ajuste que aún no había empezado; nulo si no está anulado.</summary>
    public DateTime? AnuladoEnUtc { get; private set; }

    /// <summary>Quién lo anuló; nulo si no está anulado.</summary>
    public Guid? AnuladoPorUsuarioId { get; private set; }

    /// <summary>Por qué se anuló; nulo si no está anulado.</summary>
    public string? MotivoAnulacion { get; private set; }

    private AjusteRequisitoContrato()
    {
    }

    /// <param name="tipo">El tipo de documento del requisito, para aplicar R-6 a la tolerancia.</param>
    public static AjusteRequisitoContrato Modificar(
        Guid contratoAccesoId, RequisitoPlantilla requisito, TipoDocumento tipo, ValoresModificadosRequisito valores,
        string motivo, Guid autorUsuarioId, DateOnly vigenteDesde, DateOnly? vigenteHasta, DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        var ajuste = Nuevo(contratoAccesoId, ClaseAjusteRequisito.Modificar, autorUsuarioId);
        ajuste.RequisitoId = requisito.Id;
        ajuste.NivelOrigenRequisito = requisito.NivelOrigen;
        ajuste.AplicarModificacion(requisito, tipo, valores);
        ajuste.AplicarComunes(motivo, vigenteDesde, vigenteHasta, hoy);
        return ajuste;
    }

    public static AjusteRequisitoContrato Incluir(
        Guid contratoAccesoId, TipoDocumento tipo, AtributosInclusionRequisito atributos, string motivo, Guid autorUsuarioId,
        DateOnly vigenteDesde, DateOnly? vigenteHasta, DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(tipo);
        var ajuste = Nuevo(contratoAccesoId, ClaseAjusteRequisito.Incluir, autorUsuarioId);
        ajuste.TipoDocumentoId = tipo.Id;
        ajuste.Entidad = RequisitoPlantilla.EntidadDe(tipo);
        ajuste.NivelOrigenRequisito = NivelExigencia.N3;
        ajuste.AplicarInclusion(tipo, atributos);
        ajuste.AplicarComunes(motivo, vigenteDesde, vigenteHasta, hoy);
        return ajuste;
    }

    /// <summary>Editar una modificación (D-23): sus valores, el motivo y la vigencia. El requisito no cambia.</summary>
    public void EditarModificacion(
        RequisitoPlantilla requisito, TipoDocumento tipo, ValoresModificadosRequisito valores, string motivo,
        DateOnly vigenteDesde, DateOnly? vigenteHasta, DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        ExigirEditable(ClaseAjusteRequisito.Modificar, hoy);
        if (requisito.Id != RequisitoId)
            throw new ArgumentException("El requisito de un ajuste no cambia: se hace otro ajuste.", nameof(requisito));
        AplicarModificacion(requisito, tipo, valores);
        AplicarComunes(motivo, vigenteDesde, vigenteHasta, hoy);
    }

    /// <summary>Editar una inclusión (D-23): sus atributos, el motivo y la vigencia. El tipo de documento no cambia.</summary>
    public void EditarInclusion(
        TipoDocumento tipo, AtributosInclusionRequisito atributos, string motivo, DateOnly vigenteDesde, DateOnly? vigenteHasta,
        DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(tipo);
        ExigirEditable(ClaseAjusteRequisito.Incluir, hoy);
        if (tipo.Id != TipoDocumentoId)
            throw new ArgumentException("El tipo de documento de una inclusión no cambia: se hace otra inclusión.", nameof(tipo));
        AplicarInclusion(tipo, atributos);
        AplicarComunes(motivo, vigenteDesde, vigenteHasta, hoy);
    }

    /// <summary>
    /// Retirar (D-23): editar con fin hoy, sin tocar lo demás. Uno que ya acaba hoy no cambia; uno vencido no se edita.
    /// <para>
    /// Uno que aún no ha empezado no se retira: acabarlo hoy lo dejaría acabando antes de empezar. Tampoco se puede anular
    /// sin que valga al menos un día, porque no hay estado de anulado ni borrado. Cómo se anula un ajuste futuro no está
    /// fijado (pendiente de Chris desde el 2026-12-03); hasta entonces, se acorta a un solo día.
    /// </para>
    /// </summary>
    public void Retirar(DateOnly hoy)
    {
        ExigirEditable(Clase, hoy);
        if (VigenteDesde > hoy)
            throw new InvalidOperationException(
                "Un ajuste que aún no ha empezado no se retira hoy: retirarlo lo acabaría antes de empezar.");
        VigenteHasta = hoy;
    }

    public bool EstaVigente(DateOnly dia) => VigenteDesde <= dia && (VigenteHasta is null || dia <= VigenteHasta);

    private static AjusteRequisitoContrato Nuevo(Guid contratoAccesoId, ClaseAjusteRequisito clase, Guid autorUsuarioId)
    {
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("El ajuste es de un contrato de acceso.", nameof(contratoAccesoId));
        if (autorUsuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién hace el ajuste.", nameof(autorUsuarioId));
        return new AjusteRequisitoContrato { ContratoAccesoId = contratoAccesoId, Clase = clase, AutorUsuarioId = autorUsuarioId };
    }

    private void ExigirEditable(ClaseAjusteRequisito clase, DateOnly hoy)
    {
        if (Clase != clase)
            throw new InvalidOperationException($"El ajuste es de la clase {Clase}.");
        if (VigenteHasta is { } fin && fin < hoy)
            throw new InvalidOperationException("Un ajuste vencido no se edita: se hace otro.");
    }

    private void AplicarModificacion(RequisitoPlantilla requisito, TipoDocumento tipo, ValoresModificadosRequisito valores)
    {
        ArgumentNullException.ThrowIfNull(tipo);
        ArgumentNullException.ThrowIfNull(valores);
        if (!requisito.Activo)
            throw new InvalidOperationException("Un requisito retirado no se ajusta en un contrato.");
        if (tipo.Id != requisito.TipoDocumentoId)
            throw new ArgumentException("El tipo de documento no es el del requisito.", nameof(tipo));
        if (valores.ModoVigencia is null && valores.ToleranciaDias is null && valores.BloqueaAcceso is null)
            throw new ArgumentException(
                "Un ajuste de modificación cambia al menos la vigencia, la tolerancia o si bloquea.", nameof(valores));

        var modo = valores.ModoVigencia is { } m ? ReglasCatalogoBase.ValidarEnum(m, nameof(valores.ModoVigencia)) : (ModoVigenciaRequisito?)null;
        if (modo is null && valores.VigenciaMeses is not null)
            throw new ArgumentException("Los meses de vigencia acompañan a una vigencia fija.", nameof(valores.VigenciaMeses));
        if (modo is not null)
            ValidarVigencia(modo.Value, valores.VigenciaMeses);

        if (requisito.NivelOrigen == NivelExigencia.N1)
            ExigirQueSoloEndurezca(requisito, modo, valores);

        var modoEfectivo = modo ?? requisito.ModoVigencia;
        if (valores.ToleranciaDias is { } dias)
        {
            if (dias is < 0 or > AtributosRequisito.ToleranciaMaximaDias)
                throw new ArgumentOutOfRangeException(nameof(valores.ToleranciaDias), dias,
                    $"La tolerancia va de 0 a {AtributosRequisito.ToleranciaMaximaDias} días.");
            if (modoEfectivo == ModoVigenciaRequisito.SinVencimiento)
                throw new ArgumentException("Un requisito sin vencimiento no tiene tolerancia.", nameof(valores.ToleranciaDias));
            if (dias > 0 && !ReglaToleranciaRequisito.AdmiteTolerancia(tipo))
                throw new InvalidOperationException(
                    "La aptitud médica, la formación obligatoria y los seguros nunca tienen tolerancia (R-6), y un tipo sin grupo tampoco.");
        }

        ModoVigencia = modo;
        VigenciaMeses = valores.VigenciaMeses;
        ToleranciaDias = valores.ToleranciaDias;
        BloqueaAcceso = valores.BloqueaAcceso;
    }

    /// <summary>
    /// Sobre un N1, un «Modificar» solo puede endurecerlo (B-15b, decisión del 2026-12-03, opción A): la vigencia solo pasa a una
    /// al menos igual de exigente con cualquier evidencia (<see cref="VigenciaNivel.AlMenosTanExigenteQue"/>), la tolerancia no
    /// crece y el requisito no deja de bloquear.
    /// </summary>
    private static void ExigirQueSoloEndurezca(RequisitoPlantilla requisito, ModoVigenciaRequisito? modo, ValoresModificadosRequisito valores)
    {
        if (modo is { } nuevo
            && !new VigenciaNivel(nuevo, valores.VigenciaMeses).AlMenosTanExigenteQue(new VigenciaNivel(requisito.ModoVigencia, requisito.VigenciaMeses)))
            throw new InvalidOperationException(
                "En un requisito N1 la vigencia solo se endurece: los mismos meses o menos, o un vencimiento donde no lo había.");
        if (valores.ToleranciaDias is { } dias && dias > (requisito.ToleranciaDias ?? 0))
            throw new InvalidOperationException("En un requisito N1 la tolerancia no crece.");
        if (valores.BloqueaAcceso == false && requisito.BloqueaAcceso)
            throw new InvalidOperationException("Un requisito N1 que bloquea el acceso no deja de bloquearlo.");
    }

    private void AplicarInclusion(TipoDocumento tipo, AtributosInclusionRequisito atributos)
    {
        ArgumentNullException.ThrowIfNull(atributos);
        if (tipo.Archivado)
            throw new InvalidOperationException("Un tipo de documento archivado no se pide: se pide su sustituto.");

        var modo = ReglasCatalogoBase.ValidarEnum(atributos.ModoVigencia, nameof(atributos.ModoVigencia));
        ValidarVigencia(modo, atributos.VigenciaMeses);

        var tolerancia = atributos.ToleranciaDias is 0 ? null : atributos.ToleranciaDias;
        if (tolerancia is { } dias)
        {
            if (dias is < 0 or > AtributosRequisito.ToleranciaMaximaDias)
                throw new ArgumentOutOfRangeException(nameof(atributos.ToleranciaDias), dias,
                    $"La tolerancia va de 0 a {AtributosRequisito.ToleranciaMaximaDias} días.");
            if (modo == ModoVigenciaRequisito.SinVencimiento)
                throw new ArgumentException("Un requisito sin vencimiento no tiene tolerancia.", nameof(atributos.ToleranciaDias));
            if (!ReglaToleranciaRequisito.AdmiteTolerancia(tipo))
                throw new InvalidOperationException(
                    "La aptitud médica, la formación obligatoria y los seguros nunca tienen tolerancia (R-6), y un tipo sin grupo tampoco.");
        }

        var contratacion = atributos.TiposContratacion & Trabajadores.TiposContratacion.Todos;
        if (contratacion != atributos.TiposContratacion || contratacion == Trabajadores.TiposContratacion.Ninguno)
            throw new ArgumentException("Marca al menos un tipo de contratación conocido.", nameof(atributos.TiposContratacion));
        if (Entidad != EntidadRequisito.Trabajador && contratacion != Trabajadores.TiposContratacion.Todos)
            throw new ArgumentException("El tipo de contratación solo acota requisitos de Trabajador.", nameof(atributos.TiposContratacion));

        var criterio = string.IsNullOrWhiteSpace(atributos.Criterio) ? null : atributos.Criterio.Trim();
        if (criterio?.Length > AtributosRequisito.LongitudMaximaCriterio)
            throw new ArgumentException($"El criterio tiene como máximo {AtributosRequisito.LongitudMaximaCriterio} caracteres.", nameof(atributos.Criterio));
        var ambito = ReglasCatalogoBase.ValidarEnum(atributos.AmbitoDocumento, nameof(atributos.AmbitoDocumento));

        ModoVigencia = modo;
        VigenciaMeses = atributos.VigenciaMeses;
        ToleranciaDias = tolerancia;
        BloqueaAcceso = atributos.BloqueaAcceso;
        TiposContratacion = contratacion;
        BloqueaPago = atributos.BloqueaPago;
        Criterio = criterio;
        AmbitoDocumento = ambito;
    }

    private static void ValidarVigencia(ModoVigenciaRequisito modo, int? meses)
    {
        if ((modo == ModoVigenciaRequisito.Fija) != meses.HasValue)
            throw new ArgumentException("La vigencia en meses se indica si y solo si la vigencia es fija.", nameof(meses));
        if (meses is < 1 or > AtributosRequisito.VigenciaMaximaMeses)
            throw new ArgumentOutOfRangeException(nameof(meses), meses, $"La vigencia va de 1 a {AtributosRequisito.VigenciaMaximaMeses} meses.");
    }

    private void AplicarComunes(string motivo, DateOnly vigenteDesde, DateOnly? vigenteHasta, DateOnly hoy)
    {
        if (string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Falta el motivo del ajuste.", nameof(motivo));
        var motivoLimpio = motivo.Trim();
        if (motivoLimpio.Length > LongitudMaximaMotivo)
            throw new ArgumentException($"Como máximo {LongitudMaximaMotivo} caracteres en el motivo.", nameof(motivo));
        if (vigenteHasta is { } hasta)
        {
            if (hasta < vigenteDesde)
                throw new ArgumentException("La vigencia no acaba antes de empezar.", nameof(vigenteHasta));
            if (hasta < hoy)
                throw new ArgumentException("La vigencia acaba hoy como pronto: retirar es acabarla hoy (D-23).", nameof(vigenteHasta));
        }

        Motivo = motivoLimpio;
        VigenteDesde = vigenteDesde;
        VigenteHasta = vigenteHasta;
    }
}
