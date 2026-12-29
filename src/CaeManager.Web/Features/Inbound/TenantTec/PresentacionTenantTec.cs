using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec;

/// <summary>
/// Cómo se rotula y se colorea lo que el Tenant TEC ve en sus pantallas: un único sitio para que la lista,
/// el detalle y el aviso digan lo mismo de un mismo estado.
/// </summary>
public static class PresentacionTenantTec
{
    public const string FormatoFecha = "dd/MM/yyyy";

    public static string Fecha(DateOnly fecha) => fecha.ToString(FormatoFecha);

    public static bool MuestraValidezQrPorCentro(IReadOnlyList<CentroCarneTecDto> centros) =>
        centros.Select(centro => centro.ValidoHastaQr).Distinct().Skip(1).Any();

    public static string CentroDelCarne(CentroCarneTecDto centro, string? rotuloFin, Func<DateOnly, string>? textoValidezQr)
    {
        var detalles = new List<string>(2);
        if (rotuloFin is not null && centro.FinAcceso is { } fin)
            detalles.Add($"{rotuloFin}: {Fecha(fin)}");
        if (textoValidezQr is not null && centro.ValidoHastaQr is { } hasta)
            detalles.Add(textoValidezQr(hasta));

        return detalles.Count == 0 ? centro.Nombre : $"{centro.Nombre} ({string.Join(" · ", detalles)})";
    }

    public const string FormatoFechaHora = "dd/MM/yyyy · HH:mm";

    public static string FechaHora(DateTimeOffset fecha) => fecha.ToString(FormatoFechaHora);

    /// <summary>
    /// Un instante UTC (una columna <c>...Utc</c>) en la fecha y la hora peninsulares, con la forma única del repositorio
    /// (<see cref="DiaDeNegocio.EnHoraPeninsular"/>): sin construir un <see cref="DateTimeOffset"/> con un desfase que no es el suyo.
    /// </summary>
    public static string FechaHoraPeninsular(DateTime instanteUtc) =>
        instanteUtc.EnHoraPeninsular().ToString(FormatoFechaHora, System.Globalization.CultureInfo.InvariantCulture);

    public static string? AvisoEntrega(IStringLocalizer<TextosInboundTenantTec> textos, EstadoEntregaTec entrega) => entrega switch
    {
        EstadoEntregaTec.LecturaVigente => null,
        EstadoEntregaTec.AsignacionSinConfirmar => textos["AvisoAsignacionSinConfirmar"].Value,
        EstadoEntregaTec.SinEntrega => textos["AvisoSinEntrega"].Value,
        _ => textos["AvisoEntregaDesconocida"].Value,
    };

    internal static bool ValidadoVencido(RequerimientoTec r) =>
        r.Estado == EstadoRequerimientoTec.Validado
        && r.Vigencia is VigenciaRequerimientoTec.Vencido or VigenciaRequerimientoTec.VencidoEnTolerancia;

    public const string SituacionVencido = nameof(VigenciaRequerimientoTec.Vencido);

    /// <summary>
    /// «Por gestionar»: lo que espera algo del Tenant TEC. Lo rechazado, incompleto o por subir; la vigencia vencida o por vencer
    /// y, con el documento Validado, la vigencia sin confirmar, el otro documento devuelto o la corrección para el pago. Cuenta la vigencia del último
    /// documento entregado: uno a la espera de validación sigue en la lista si vence pronto o ya venció, igual lo haya aceptado el
    /// Tenant TCE sin que aquí se vea (aptitud) o no. La lista, el recuento de su pestaña y el aviso de Inicio usan este criterio.
    /// </summary>
    public static bool PorGestionar(EstadoRequerimientoTec estado, VigenciaRequerimientoTec vigencia, SustitutaTec? sustituta,
        EstadoRequerimientoTec? revisionParaElPago) => estado switch
        {
            EstadoRequerimientoTec.Rechazado or EstadoRequerimientoTec.Incompleto or EstadoRequerimientoTec.PendienteDeSubir => true,
            EstadoRequerimientoTec.Guardado or EstadoRequerimientoTec.PendienteDeValidar => PideAtencion(vigencia),
            EstadoRequerimientoTec.Validado => sustituta?.Estado switch
            {
                EstadoRequerimientoTec.Rechazado or EstadoRequerimientoTec.Incompleto => true,
                // Con un sustituto entregado y vigente, el Tenant TEC ya ha hecho su parte aunque el validado venza o haya
                // vencido. Un sustituto vencido no llega como «a la espera», así que la fila sigue; la lectura no trae la
                // caducidad del que espera, de modo que uno por vencer no se distingue y la fila sale.
                EstadoRequerimientoTec.PendienteDeValidar => false,
                // Validado sin vigencia confirmada: la fila ya se pinta como aviso y el documento se puede renovar. A la espera de
                // validación, en cambio, no tener todavía vigencia confirmada no pide nada a quien lo entregó.
                _ => revisionParaElPago is not null || vigencia == VigenciaRequerimientoTec.SinVigencia || PideAtencion(vigencia),
            },
            _ => false,
        };

    private static bool PideAtencion(VigenciaRequerimientoTec vigencia) =>
        vigencia is VigenciaRequerimientoTec.Proximo or VigenciaRequerimientoTec.Urgente
            or VigenciaRequerimientoTec.Vencido or VigenciaRequerimientoTec.VencidoEnTolerancia;

    /// <summary>En un Centro de baja no queda nada por gestionar.</summary>
    public static bool PorGestionar(RequerimientoTec r) => r.Impedimento != ImpedimentoSubidaTec.CentroEliminado && PorGestionar(r.Estado, r.Vigencia, r.Sustituta, r.RevisionParaElPago);

    /// <summary>Las dos vigencias que se rotulan «Por vencer» son una sola opción del filtro.</summary>
    public static VigenciaRequerimientoTec VigenciaDeFiltro(VigenciaRequerimientoTec vigencia) =>
        vigencia == VigenciaRequerimientoTec.Urgente ? VigenciaRequerimientoTec.Proximo : vigencia;

    /// <summary>La situación que comparten la fila, la franja y su filtro: el estado de validación, o vencido si el Validado caducó.</summary>
    public static string Situacion(RequerimientoTec r) => ValidadoVencido(r) ? SituacionVencido : r.Estado.ToString();

    /// <summary>
    /// Un requerimiento tiene un solo estado: el de la validación (el mismo de la franja), salvo que el documento Validado
    /// haya vencido; entonces se rotula como en Documentos, «Vencido».
    /// </summary>
    public static string RotuloRequerimiento(IStringLocalizer<TextosInboundTenantTec> textos, RequerimientoTec r) =>
        ValidadoVencido(r) ? Vigencia(textos, r.Vigencia) : Estado(textos, r.Estado);

    public static bool ValidadoPorVencer(RequerimientoTec r) =>
        r.Estado == EstadoRequerimientoTec.Validado && r.Vigencia is VigenciaRequerimientoTec.Proximo or VigenciaRequerimientoTec.Urgente;

    public static TonoBadge TonoRequerimiento(RequerimientoTec r) =>
        r.Estado != EstadoRequerimientoTec.Validado || r.Vigencia == VigenciaRequerimientoTec.Vigente || ValidadoPorVencer(r)
            ? TonoEstado(r.Estado)
            : r.Vigencia == VigenciaRequerimientoTec.SinVigencia ? TonoBadge.Advertencia : TonoVigencia(r.Vigencia);

    // El documento que hay no es lo que se pide (un registro sin archivo): decir «Vigente» parecería que ya está entregado.
    private static bool SoloFecha(RequerimientoTec r) =>
        r.Estado == EstadoRequerimientoTec.PendienteDeSubir && r.Vigencia == VigenciaRequerimientoTec.Vigente;

    /// <summary>Lo que acompaña a la fecha en la columna «Vence»: «Vence hoy · 2 vigencias». Nula si no hay nada que decir.</summary>
    public static string? DetalleVigencia(IStringLocalizer<TextosInboundTenantTec> textos, RequerimientoTec r, DateOnly hoy)
    {
        if (SoloFecha(r) || LineaVigencia(textos, r) is null)
            return null;

        var rotulo = ValidadoVencido(r) ? Estado(textos, r.Estado) : Vigencia(textos, r.Vigencia);
        if (ValidadoPorVencer(r) && r.Hasta is { } hasta)
        {
            var dias = hasta.DayNumber - hoy.DayNumber;
            rotulo = dias switch
            {
                0 => textos["ReqVenceHoy"],
                1 => textos["ReqVenceManana"],
                > 1 => textos["ReqVenceDias", dias],
                _ => rotulo,
            };
        }
        // El número de vigencias acompaña a una fecha, como en la ficha: sin fecha no se pone.
        return r.Vigencias > 1 && r.Hasta is not null ? $"{rotulo} · {textos["ReqVigencias", r.Vigencias]}" : rotulo;
    }

    /// <summary>La vigencia en una línea, bajo el estado de la ficha: «hasta 04/03/2027 · 2 vigencias». Nula si no hay nada que decir.</summary>
    public static string? LineaVigencia(IStringLocalizer<TextosInboundTenantTec> textos, RequerimientoTec r)
    {
        if (r.Hasta is null && r.Vigencia == VigenciaRequerimientoTec.SinVigencia && r.Estado != EstadoRequerimientoTec.Validado)
            return null;

        if (SoloFecha(r))
            return r.Hasta is { } vence ? $"{textos["ReqColVence"]}: {Fecha(vence)}" : null;

        // Lo que el rótulo ya dice no se repite debajo: en un vencido, la línea conserva que el documento estaba validado.
        var rotulo = ValidadoVencido(r) ? Estado(textos, r.Estado) : Vigencia(textos, r.Vigencia);
        if (r.Hasta is not { } hasta)
            return rotulo;

        var fecha = textos["ReqHasta", Fecha(hasta)].Value;
        var linea = ValidadoPorVencer(r) ? fecha : $"{rotulo} · {fecha}";
        return r.Vigencias > 1 ? $"{linea} · {textos["ReqVigencias", r.Vigencias]}" : linea;
    }

    /// <summary>
    /// Qué pasa con el documento Validado al subir otro (decisión del 2026-12-18): el nuevo no cuenta hasta que se valide.
    /// Nulo si no hay un documento Validado. No promete un relevo: una corrección puede ser de un documento independiente.
    /// </summary>
    public static string? AvisoSustitucion(IStringLocalizer<TextosInboundTenantTec> textos, RequerimientoTec r) =>
        r.Estado != EstadoRequerimientoTec.Validado ? null
        : r.Vigencia is VigenciaRequerimientoTec.SinVigencia or VigenciaRequerimientoTec.Vencido or VigenciaRequerimientoTec.VencidoEnTolerancia
            ? textos["SbSustituyeSinVigencia", r.ClienteEmpresarial].Value
        : r.Hasta is { } hasta ? textos["SbSustituyeHasta", r.ClienteEmpresarial, Fecha(hasta)].Value
        : textos["SbSustituye", r.ClienteEmpresarial].Value;

    /// <summary>
    /// El Centro ha devuelto el certificado de aptitud. Solo se devuelve por sus fechas (Chris, 2026-12-26), y la lectura no trae
    /// motivos de un documento de salud: se dice qué hay que hacer. Sin rechazo en el historial es una revisión por reingreso.
    /// </summary>
    public static bool CertificadoDevuelto(RequerimientoTec r) => r.EsAptitudMedica
        && r.Historial is [{ Estado: EstadoRequerimientoTec.Rechazado, Motivo: null or "" }, ..];

    public static string Estado(IStringLocalizer<TextosInboundTenantTec> textos, EstadoRequerimientoTec estado) => estado switch
    {
        EstadoRequerimientoTec.Rechazado => textos["EstadoRechazado"],
        EstadoRequerimientoTec.PendienteDeSubir => textos["EstadoPendienteSubir"],
        EstadoRequerimientoTec.Incompleto => textos["EstadoIncompleto"],
        EstadoRequerimientoTec.PendienteDeValidar => textos["EstadoPendienteValidar"],
        EstadoRequerimientoTec.Guardado => textos["EstadoGuardado"],
        _ => textos["EstadoValidado"],
    };

    public static TonoBadge TonoEstado(EstadoRequerimientoTec estado) => estado switch
    {
        EstadoRequerimientoTec.Rechazado => TonoBadge.Peligro,
        EstadoRequerimientoTec.PendienteDeSubir => TonoBadge.Advertencia,
        EstadoRequerimientoTec.Incompleto => TonoBadge.Advertencia,
        EstadoRequerimientoTec.PendienteDeValidar => TonoBadge.Info,
        EstadoRequerimientoTec.Guardado => TonoBadge.Advertencia,
        _ => TonoBadge.Exito,
    };

    public static string Vigencia(IStringLocalizer<TextosInboundTenantTec> textos, VigenciaRequerimientoTec vigencia) => vigencia switch
    {
        VigenciaRequerimientoTec.Vigente => textos["VigVigente"],
        VigenciaRequerimientoTec.Proximo => textos["VigProximo"],
        VigenciaRequerimientoTec.Urgente => textos["VigUrgente"],
        VigenciaRequerimientoTec.Vencido => textos["VigVencido"],
        VigenciaRequerimientoTec.VencidoEnTolerancia => textos["VigTolerancia"],
        _ => textos["VigSin"],
    };

    public static TonoBadge TonoVigencia(VigenciaRequerimientoTec vigencia) => vigencia switch
    {
        VigenciaRequerimientoTec.Vigente => TonoBadge.Exito,
        VigenciaRequerimientoTec.Proximo => TonoBadge.Advertencia,
        VigenciaRequerimientoTec.Urgente => TonoBadge.Peligro,
        VigenciaRequerimientoTec.Vencido => TonoBadge.Peligro,
        VigenciaRequerimientoTec.VencidoEnTolerancia => TonoBadge.Tolerancia,
        _ => TonoBadge.Neutro,
    };

    /// <summary>
    /// El nombre con el documento de identidad ya enmascarado, que distingue a dos Trabajadores del mismo nombre. Sin documento,
    /// solo el nombre.
    /// </summary>
    public static string ConDocumento(string nombre, string? documento) =>
        string.IsNullOrWhiteSpace(documento) ? nombre : $"{nombre} · {documento}";

    /// <summary>
    /// «DNI ****678Z», «NIE ****772D» o «Pasaporte ****4567»: el documento ya enmascarado, precedido de su tipo. Sin documento,
    /// vacío.
    /// </summary>
    public static string DocumentoConTipo(
        IStringLocalizer<TextosInboundTenantTec> textos, TipoDocumentoTrabajador? tipo, string documento)
    {
        if (string.IsNullOrEmpty(documento))
            return string.Empty;

        return tipo switch
        {
            TipoDocumentoTrabajador.Dni => $"{textos["AcDni"]} {documento}",
            TipoDocumentoTrabajador.Nie => $"{textos["AcNie"]} {documento}",
            TipoDocumentoTrabajador.Pasaporte => $"{textos["AcPasaporte"]} {documento}",
            _ => documento,
        };
    }

    public static string Entidad(IStringLocalizer<TextosInboundTenantTec> textos, EntidadRequerimientoTec entidad) => entidad switch
    {
        EntidadRequerimientoTec.Trabajador => textos["EntidadTrabajador"],
        EntidadRequerimientoTec.Vehiculo => textos["EntidadVehiculo"],
        _ => textos["EntidadEmpresa"],
    };

    /// <summary>Cómo se registró un ingreso, en el lenguaje de quien lo lee: nunca el nombre del valor.</summary>
    public static string Medio(IStringLocalizer<TextosInboundTenantTec> textos, MedioRegistroAcceso medio) => medio switch
    {
        MedioRegistroAcceso.PorteriaWeb => textos["MiMedioPorteria"],
        MedioRegistroAcceso.SinConexion => textos["MiMedioSinConexion"],
        MedioRegistroAcceso.LectorTercero => textos["MiMedioLector"],
        MedioRegistroAcceso.Manual => textos["MiMedioManual"],
        _ => textos["MiMedioOtro"],
    };

    /// <summary>Qué le pasa al tipo de documento propio que haría falta para subir, con su nombre.</summary>
    public static string ProblemaTipo(IStringLocalizer<TextosInboundTenantTec> textos, ProblemaTipoPropioTec problema, string tipo) =>
        textos[problema switch
        {
            ProblemaTipoPropioTec.Falta => "ReqTipoFalta",
            ProblemaTipoPropioTec.DeSalud => "ReqTipoDeSalud",
            ProblemaTipoPropioTec.NombrePedidoNoValido => "ReqTipoNombrePedido",
            ProblemaTipoPropioTec.FaltaSinRemedioPropio => "ReqTipoFaltaSinRemedioPropio",
            _ => "ReqTipoNoUtilizable",
        }, tipo];

    /// <summary>Por qué no se puede subir desde la pantalla y qué hacer, para la ficha del requerimiento.</summary>
    public static string Impedimento(IStringLocalizer<TextosInboundTenantTec> textos, ImpedimentoSubidaTec impedimento, int vigentes) =>
        impedimento switch
        {
            ImpedimentoSubidaTec.DocumentoDelCentro => textos["DetDocumentoDelCentro"],
            ImpedimentoSubidaTec.DocumentoDelCliente => textos["DetDocumentoDelCliente"],
            ImpedimentoSubidaTec.CentroEliminado => textos["DetCentroEliminado"],
            _ => textos["DetVariosVigentes", vigentes],
        };

    /// <summary>Un requerimiento que admite ahora un documento nuevo. Qué pasa con el Validado lo dice <see cref="AvisoSustitucion"/>.</summary>
    public static bool AdmiteSubida(RequerimientoTec requerimiento) =>
        requerimiento.Accion == AccionRequerimientoTec.Subir;
}
