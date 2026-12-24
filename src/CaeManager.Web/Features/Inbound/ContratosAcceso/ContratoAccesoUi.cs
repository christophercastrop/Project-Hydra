using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Presentación común de un contrato de acceso en el listado, el detalle y el alta: rótulo y tono del estado, tipo, vigencia
/// y franja de estados. Una sola tabla para que las tres pantallas no se contradigan.
/// </summary>
public static class ContratoAccesoUi
{
    /// <summary>Con DNI o NIE el servidor nunca da coincidencia (B-07, «Autónomos») y la búsqueda gasta límite: no se ofrece vincular.</summary>
    public static bool EsPersonaFisica(string? identificacion) =>
        ValidadorIdentificacion.Normalizar(identificacion) is { } documento
        && ValidadorIdentificacion.Analizar(documento).Tipo is TipoIdentificacion.Dni or TipoIdentificacion.Nie;

    /// <summary>Se vincula con la Empresa contratista mientras el contrato no esté cerrado. La autoridad es la de VincularTenantContratistaCommand.</summary>
    public static bool AdmiteVinculo(ContratoAccesoDto contrato) => !contrato.Vinculado
        && contrato.Estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido;

    /// <summary>Fijar condiciones solo vale en un contrato Pendiente de confirmar o Activo (FijarCondicionesContratoAccesoCommand).</summary>
    public static bool PuedeEditarCondiciones(ContratoAccesoDto contrato) =>
        contrato.Estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Activo;

    /// <summary>Renovar mueve la fecha de fin: un Activo o Suspendido con fin contratado.</summary>
    public static bool PuedeRenovar(ContratoAccesoDto contrato) =>
        contrato.Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido && contrato.FechaFin is not null;

    /// <summary>Solo un Activo se suspende, también si aún no ha empezado. La autoridad es la de CambiarSuspensionContratoAccesoCommand.</summary>
    public static bool PuedeSuspender(ContratoAccesoDto contrato) => contrato.Estado == EstadoContratoAcceso.Activo;

    /// <summary>Un Suspendido ya finalizado llega con estado efectivo Finalizado: no se reanuda.</summary>
    public static bool PuedeReanudar(ContratoAccesoDto contrato) => contrato.Estado == EstadoContratoAcceso.Suspendido;

    /// <summary>
    /// Empresas contratistas con Participación activa en este contrato, sean o no subcontratistas; la principal no cuenta si se
    /// retiró. En un contrato general cada Empresa contratista tiene su propio contrato, así que las demás no cuentan aquí.
    /// </summary>
    public static int EmpresasParticipantes(ContratoAccesoDto contrato) => contrato.Participaciones
        .Where(p => p.Estado == EstadoParticipacionContrato.Activa).Select(p => p.EmpresaContratistaId).Distinct().Count();

    /// <summary>
    /// Si la Empresa contratista del contrato, la única que se puede vincular, conserva su Participación ese día aunque aún no
    /// haya empezado. Sin Participaciones consultadas no se afirma que falte.
    /// </summary>
    public static bool PrincipalSigueEnElContrato(ContratoAccesoDto contrato, DateOnly dia) =>
        !contrato.ParticipacionesCargadas || ParticipacionesDeLaPrincipal(contrato, dia).Any();

    /// <summary>El criterio de <c>ParticipacionContratoAcceso.VigenteEn</c> para la Empresa contratista del contrato.</summary>
    public static bool PrincipalParticipa(ContratoAccesoDto contrato, DateOnly dia) =>
        !contrato.ParticipacionesCargadas || ParticipacionesDeLaPrincipal(contrato, dia).Any(p => p.FechaAlta <= dia);

    private static IEnumerable<ParticipacionContratoAccesoDto> ParticipacionesDeLaPrincipal(ContratoAccesoDto contrato, DateOnly dia) =>
        contrato.Participaciones.Where(p => p.EmpresaContratistaId == contrato.EmpresaContratistaId
            && (p.Estado == EstadoParticipacionContrato.Activa
                || (p.Estado == EstadoParticipacionContrato.Retirada && dia < p.FechaRetirada)));

    /// <summary>
    /// Si el contrato, estando Activo, da acceso ese día: vínculo, fechas y Participación de su Empresa contratista. No mira el
    /// estado, que es lo que cambia al suspender o reanudar.
    /// </summary>
    public static bool DariaAcceso(ContratoAccesoDto contrato, DateOnly dia) =>
        contrato.Vinculado && contrato.FechaInicio <= dia && (contrato.FechaFin is not { } fin || dia <= fin)
        && PrincipalParticipa(contrato, dia);

    public static bool PuedeEditarFinONotas(ContratoAccesoDto contrato) => contrato.EstaAbierto
        && (contrato.Estado == EstadoContratoAcceso.Activo
            || (contrato.NotasVisibles && contrato.Estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Suspendido));

    public static string ClaveEditarFinYNotas(ContratoAccesoDto contrato) => contrato.Estado != EstadoContratoAcceso.Activo ? "EditarNotas"
        : contrato.NotasVisibles ? "EditarFinYNotas" : "EditarFin";

    /// <summary>Opciones de los formularios, expuestas aquí para que el markup no itere genéricos.</summary>
    public static IReadOnlyList<TipoContratoAcceso> Tipos { get; } = Enum.GetValues<TipoContratoAcceso>();

    public static IReadOnlyList<PropiaActividadContrato> PropiasActividad { get; } = Enum.GetValues<PropiaActividadContrato>();

    public static IReadOnlyList<int> Niveles { get; } = Enumerable.Range(0, CondicionesContratoAcceso.NivelSubcontrataMaximo + 1).ToArray();

    /// <summary>Valor con el que el alta abre el selector de nivel: el nivel por defecto del dominio, como texto de la opción.</summary>
    public static string NivelPropuesto { get; } =
        CondicionesContratoAcceso.NivelSubcontrataPorDefecto.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string ClaveEstado(EstadoContratoAcceso estado) => estado switch
    {
        EstadoContratoAcceso.PendienteDeConfirmar => "EstadoPendienteDeConfirmar",
        EstadoContratoAcceso.Activo => "EstadoActivo",
        EstadoContratoAcceso.Suspendido => "EstadoSuspendido",
        EstadoContratoAcceso.Finalizado => "EstadoFinalizado",
        EstadoContratoAcceso.Cancelado => "EstadoCancelado",
        EstadoContratoAcceso.Rechazado => "EstadoRechazado",
        _ => "EstadoActivo",
    };

    public static TonoBadge Tono(EstadoContratoAcceso estado) => estado switch
    {
        EstadoContratoAcceso.PendienteDeConfirmar => TonoBadge.Advertencia,
        EstadoContratoAcceso.Activo => TonoBadge.Exito,
        EstadoContratoAcceso.Suspendido => TonoBadge.Advertencia,
        EstadoContratoAcceso.Finalizado => TonoBadge.Neutro,
        EstadoContratoAcceso.Cancelado => TonoBadge.Neutro,
        EstadoContratoAcceso.Rechazado => TonoBadge.Peligro,
        _ => TonoBadge.Neutro,
    };

    public static string ClaveTipo(TipoContratoAcceso tipo) => tipo switch
    {
        TipoContratoAcceso.Fijo => "TipoFijo",
        TipoContratoAcceso.Recurrente => "TipoRecurrente",
        TipoContratoAcceso.Temporal => "TipoTemporal",
        TipoContratoAcceso.Puntual => "TipoPuntual",
        TipoContratoAcceso.Obra => "TipoObra",
        TipoContratoAcceso.Emergencia => "TipoEmergencia",
        _ => "TipoFijo",
    };

    public static string ClavePropiaActividad(PropiaActividadContrato valor) => valor switch
    {
        PropiaActividadContrato.Si => "PropiaActividadSi",
        PropiaActividadContrato.No => "PropiaActividadNo",
        _ => "PropiaActividadNoLoSe",
    };

    /// <summary>
    /// Estados de la franja. Los de la maqueta (Pendiente de confirmar, Activo, Finalizado y Rechazado) más los dos que el
    /// backend ya distingue y la maqueta no pinta (Suspendido y Cancelado): sin ellos la cifra de «Todos» no sumaría.
    /// </summary>
    public static IReadOnlyList<OpcionFranjaEstado> Franja(IStringLocalizer<TextosContratosAcceso> textos) =>
    [
        Opcion(textos, EstadoContratoAcceso.PendienteDeConfirmar),
        Opcion(textos, EstadoContratoAcceso.Activo),
        Opcion(textos, EstadoContratoAcceso.Suspendido),
        Opcion(textos, EstadoContratoAcceso.Finalizado),
        Opcion(textos, EstadoContratoAcceso.Cancelado),
        Opcion(textos, EstadoContratoAcceso.Rechazado),
    ];

    private static OpcionFranjaEstado Opcion(IStringLocalizer<TextosContratosAcceso> textos, EstadoContratoAcceso estado) =>
        new(textos[ClaveEstado(estado)].Value, Tono(estado), estado.ToString());

    /// <summary>
    /// Orden del listado (maqueta): Finalizado primero, después los vivos por fecha de fin (los indefinidos al final de
    /// ellos) y al final los que no llegaron a empezar (Rechazado y Cancelado).
    /// </summary>
    public static int RangoDeOrden(EstadoContratoAcceso estado) => estado switch
    {
        EstadoContratoAcceso.Finalizado => 0,
        EstadoContratoAcceso.Rechazado or EstadoContratoAcceso.Cancelado => 2,
        _ => 1,
    };

    /// <summary>La vigencia en palabras: «En vigor», «Vence en N días», «Terminó el …», «Empieza en N días», «Termina hoy» o «No empezó».</summary>
    public static string Vigencia(
        ContratoAccesoVista contrato, DateOnly hoy, IStringLocalizer<TextosContratosAcceso> textos)
    {
        if (contrato.Estado is EstadoContratoAcceso.Rechazado or EstadoContratoAcceso.Cancelado)
            return textos["VigenciaNoEmpezo"].Value;

        if (contrato.Estado == EstadoContratoAcceso.Finalizado)
            return textos["VigenciaTermino", Fecha(contrato.FechaCierreReal ?? contrato.FechaFin)].Value;

        if (hoy < contrato.FechaInicio)
        {
            var diasHastaInicio = contrato.FechaInicio.DayNumber - hoy.DayNumber;
            return diasHastaInicio == 1
                ? textos["VigenciaEmpiezaEnUnDia"].Value
                : textos["VigenciaEmpiezaEn", diasHastaInicio].Value;
        }

        if (contrato.FechaFin is not { } fin)
            return textos["VigenciaEnVigor"].Value;

        var dias = fin.DayNumber - hoy.DayNumber;
        return dias switch
        {
            < 0 => textos["VigenciaTermino", Fecha(fin)].Value,
            0 => textos["VigenciaTerminaHoy"].Value,
            1 => textos["VigenciaVenceEnUnDia"].Value,
            <= ObtenerContratosAccesoQuery.DiasDeAvisoDeVencimiento => textos["VigenciaVenceEn", dias].Value,
            _ => textos["VigenciaEnVigor"].Value,
        };
    }

    /// <summary>Rango «inicio – fin»; sin fin, «Desde inicio» (el contrato indefinido).</summary>
    public static string Rango(DateOnly inicio, DateOnly? fin, IStringLocalizer<TextosContratosAcceso> textos) =>
        fin is { } f
            ? textos["VigenciaRango", Fecha(inicio), Fecha(f)].Value
            : textos["VigenciaDesde", Fecha(inicio)].Value;

    public static string Fecha(DateOnly? fecha) => MascaraFecha.Formatear(fecha);

    /// <summary>
    /// Finalizar desde Activo o Suspendido y con el contrato ya empezado (el cierre no puede ser anterior al inicio; DECISION_LOG
    /// 2026-12-06: un Suspendido ya empezado también se finaliza, para que un vínculo equivocado tenga salida). Un Suspendido que no
    /// ha empezado no se finaliza: se elimina. Es la regla de <c>ContratoAcceso.Finalizar</c>, que es la autoridad. La regla es del
    /// detalle (el botón «Finalizar»); está aquí para que los textos del vínculo no prometan otra salida.
    /// </summary>
    public static bool PuedeFinalizar(EstadoContratoAcceso estado, DateOnly inicio, DateOnly hoy) =>
        estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido && inicio <= hoy;

    /// <summary>DN1 (DECISION_LOG): un contrato solo se elimina si está Cancelado o no ha empezado.</summary>
    public static bool PuedeEliminar(EstadoContratoAcceso estado, DateOnly inicio, DateOnly hoy) =>
        estado == EstadoContratoAcceso.Cancelado || inicio > hoy;

    /// <summary>
    /// La salida que la pantalla ofrece de verdad para corregir un vínculo equivocado, según el estado del contrato: finalizarlo,
    /// eliminarlo (aún no ha empezado) o, si espera la confirmación de la Empresa contratista y no tiene ninguna de las dos, Soporte
    /// TALVEG: la Empresa contratista no tiene botón para rechazarlo (decisión de Chris, 2026-12-05). Un contrato en estado final (Finalizado, Cancelado o Rechazado) no tiene nada que corregir.
    /// </summary>
    public static SalidaDeCorreccion SalidaParaCorregir(EstadoContratoAcceso estado, DateOnly inicio, DateOnly hoy)
    {
        if (estado is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado)
            return SalidaDeCorreccion.Cerrado;
        if (PuedeFinalizar(estado, inicio, hoy))
            return SalidaDeCorreccion.Finalizar;
        if (PuedeEliminar(estado, inicio, hoy))
            return SalidaDeCorreccion.Eliminar;
        return estado == EstadoContratoAcceso.PendienteDeConfirmar ? SalidaDeCorreccion.Soporte : SalidaDeCorreccion.Ninguna;
    }

    /// <summary>«N de cupo» / «Sin límite» según el cupo de Trabajadores del contrato.</summary>
    public static string TextoCupo(int? cupo, IStringLocalizer<TextosContratosAcceso> textos) =>
        cupo is { } n ? textos["CupoLimitado", n].Value : textos["CupoSinLimite"].Value;

    /// <summary>Los dos límites de Trabajadores del contrato, o «Sin límite» si no tiene ninguno.</summary>
    public static IReadOnlyList<string> TextosLimites(ContratoAccesoDto contrato, IStringLocalizer<TextosContratosAcceso> textos)
    {
        var limites = new List<string>(2);
        if (contrato.CupoTrabajadores is { } porEmpresa) limites.Add(textos["LimitePorEmpresa", porEmpresa]);
        if (contrato.CupoTrabajadoresSubcontratista is { } porSubcontratista) limites.Add(textos["LimitePorSubcontratista", porSubcontratista]);
        return limites.Count > 0 ? limites : [textos["CupoSinLimite"]];
    }

    public static string LineaLimites(ContratoAccesoDto contrato, IStringLocalizer<TextosContratosAcceso> textos) =>
        string.Join(" · ", TextosLimites(contrato, textos));
}

/// <summary>Cómo se corrige un vínculo equivocado desde la pantalla (ver <see cref="ContratoAccesoUi.SalidaParaCorregir"/>).</summary>
public enum SalidaDeCorreccion
{
    /// <summary>El contrato está en un estado final (Finalizado, Cancelado o Rechazado): no hay nada que corregir y el aviso no se enseña.</summary>
    Cerrado,

    /// <summary>«Finalizar» está disponible.</summary>
    Finalizar,

    /// <summary>«Eliminar» está disponible (el contrato no ha empezado).</summary>
    Eliminar,

    /// <summary>Espera la confirmación y no se puede finalizar ni eliminar: se pide a Soporte TALVEG.</summary>
    Soporte,

    /// <summary>
    /// Ninguna de las anteriores: el texto dice solo que se vincula una vez. Desde que un Suspendido ya empezado se finaliza
    /// (DECISION_LOG 2026-12-06) ningún estado conocido llega aquí; se conserva como salida segura para un estado nuevo, que no
    /// prometerá una salida que la pantalla no ofrezca.
    /// </summary>
    Ninguna,
}

/// <summary>Los campos de un contrato que usa la presentación, para que no dependa de si viene de la fila o del detalle.</summary>
public sealed record ContratoAccesoVista(
    EstadoContratoAcceso Estado, DateOnly FechaInicio, DateOnly? FechaFin, DateOnly? FechaCierreReal);
