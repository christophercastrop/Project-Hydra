using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// El aviso de contrato nuevo con datos reales (B-09b, PLAN-B09 § aviso de contrato nuevo): lee los Tenants TCE que esperan
/// la confirmación del par por <see cref="ObtenerAvisosContratoNuevoQuery"/> y confirma con <see cref="DecidirTenantTceCommand"/>.
/// La autoridad la deciden los handlers (solo un Administrador con cuenta del propio Tenant TEC, B9-2); aquí solo se traduce.
/// El Inicio monta el aviso para todos los usuarios, así que quien no tiene ParticipanteTec ni llega a preguntar (un filtro de
/// presentación, no la barrera). Al resto, quien no es ese Administrador recibe una lista vacía, y el fallo que aún puede llegar
/// (el encargo no pleno) se trata también como «sin avisos».
/// </summary>
/// <remarks>
/// La lectura vinculada de los contratos (<c>app_inbound_tec_contratos_vinculados</c>) da el Tenant TCE, el Centro y las
/// fechas y el estado del contrato: quién dio de alta el contrato y cuándo, su tipo, sus Actividades, quién entra, la dirección y el
/// cupo del Centro, sus requisitos y los documentos pedidos quedan en null, y el aviso no los enseña antes que inventarlos.
/// Deuda terminológica: <c>clienteEmpresarialId</c> lleva aquí el <c>TenantTceId</c>, como en <see cref="QuienLeeTenantTecConBackend"/>.
/// </remarks>
public sealed class AvisoContratoTenantTecConBackend(IMediator mediator, IAutorizacionInbound autorizacion, PuertaAccesoDatos puerta, IStringLocalizer<TextosInboundTenantTec> textos)
    : IAvisoContratoTenantTec
{
    public bool Disponible => true;

    public async Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default)
    {
        // Filtro de presentación, no la barrera: el Inicio monta el aviso para todos los usuarios, y la Query responde SinCapacidad a quien no es
        // Administrador del lado TEC, un fallo que LoggingBehavior cuenta en la ventana de salud operativa. Quien no pasa aquí no pregunta;
        // la autoridad sigue siendo la de la Query (y la del Command al confirmar), que repite la comprobación.
        // Por la PuertaAccesoDatos: el Inicio encadena sus Queries sobre el DbContext del circuito mientras este componente carga, y con un
        // Tenant seleccionado la capacidad lee de la base (el rol por operación) fuera de MediatR. Sin la puerta, dos operaciones en vuelo
        // sobre el mismo contexto ("A second operation was started") podrían tumbar el panel del Inicio.
        if (!await puerta.EjecutarAsync(() => autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct), ct))
            return [];

        var avisos = await mediator.Send(new ObtenerAvisosContratoNuevoQuery(), ct);
        return avisos.EsExitoso ? avisos.Valor.Select(Traducir).ToList() : [];
    }

    public async Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default)
    {
        if (aviso.Lectura is not { TienePendientes: true } lectura || lectura.TenantTceId != aviso.ClienteEmpresarialId)
            return ResultadoAccionTec.Error;

        var comando = new DecidirTenantTceCommand(lectura.TenantTceId, Confirmar: true) { AvisoVisto = lectura };
        return (await mediator.Send(comando, ct)).EsExitoso ? ResultadoAccionTec.Hecho : ResultadoAccionTec.Error;
    }

    private AvisoContratoTec Traducir(AvisoContratoNuevoDto aviso)
    {
        var cliente = aviso.Nombre ?? textos["QlClienteSinNombre"].Value;
        var mixto = aviso.TienePendientes && aviso.Contratos.Any(c => !c.PendienteDeConfirmar);
        var filas = mixto
            ? aviso.Contratos
            : aviso.Contratos.Where(c => c.CentroNombre is not null).DistinctBy(c => c.CentroId);
        var fin = aviso.Contratos.All(c => c.FechaFin is not null) ? aviso.Contratos.Max(c => c.FechaFin) : null;

        return new AvisoContratoTec(
            aviso.TenantTceId,
            cliente,
            Iniciales(cliente),
            Fecha: null,
            Por: null,
            aviso.Contratos.Count,
            Tipo: null,
            Vigencia(aviso.Contratos.Min(c => c.FechaInicio), fin),
            Actividades: null,
            Entran: null,
            filas.Select(c => new CentroAvisoTec(c.CentroNombre ?? textos["McCentroSinNombre"].Value,
                    Direccion: null, Cupo: null, Requisitos: null, Propios: [],
                    PendienteDeConfirmar: mixto ? c.PendienteDeConfirmar : null,
                    Vigencia: mixto ? Vigencia(c.FechaInicio, c.FechaFin) : null))
                .ToList(),
            DocumentosAportados: null,
            DocumentosPedidos: null,
            TienePendientes: aviso.TienePendientes)
        {
            Lectura = aviso with { Contratos = aviso.Contratos.ToArray() },
        };
    }

    private string Vigencia(DateOnly inicio, DateOnly? fin) => fin is { } hasta
        ? textos["AvVigenciaRango", PresentacionTenantTec.Fecha(inicio), PresentacionTenantTec.Fecha(hasta)].Value
        : textos["AvVigenciaDesde", PresentacionTenantTec.Fecha(inicio)].Value;

    internal static string Iniciales(string nombre) =>
        string.Concat(nombre
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => char.IsLetterOrDigit(p[0]))
            .Take(2)
            .Select(p => char.ToUpperInvariant(p[0])));
}
