using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

/// <summary>
/// Un Trabajador presente ahora en el Centro (AF-10). Solo el nombre de la instantánea del registro, su Empresa contratista y
/// cuándo entró: ni documento, ni Id del Trabajador, ni quién registró (minimización, como la bitácora). El DNI parcial que
/// pide D-3 queda fuera: <c>RegistroAcceso</c> no guarda el documento, y el de la credencial se lee hoy solo para el informe de
/// permanencia (<see cref="IBitacoraAccesoQueryContext.DocumentosDeCredencial"/>).
/// </summary>
public sealed record PresenteAhoraDto(string Trabajador, Guid EmpresaContratistaId, string? EmpresaContratista, DateTime EntradaUtc)
{
    /// <summary>Solo en portería, para confirmar la salida de esta entrada concreta.</summary>
    public Guid? EntradaParaSalidaManualId { get; init; }
}

/// <summary>El recuento por Empresa contratista de la lista de presentes, para la cabecera impresa de la evacuación.</summary>
public sealed record RecuentoPresentesEmpresaDto(Guid EmpresaContratistaId, string? EmpresaContratista, int Presentes);

/// <summary>
/// Quién está dentro del Centro según el registro: la lista completa (sin paginar, es la de evacuación) y su recuento por Empresa
/// contratista. <see cref="Centro"/> es nulo si el Centro no tiene nombre legible.
/// </summary>
public sealed record PresentesAhoraDto(
    Guid CentroId, string? Centro, int Total,
    IReadOnlyList<RecuentoPresentesEmpresaDto> PorEmpresaContratista, IReadOnlyList<PresenteAhoraDto> Presentes)
{
    public static PresentesAhoraDto Vacio(Guid centroId) => new(centroId, null, 0, [], []);
}

/// <summary>
/// La definición única de «presente» (AF-10, sin tabla nueva): un Trabajador está presente en un Centro cuando la <b>última</b>
/// fila de su registro en él es una entrada. Como en <c>UltimoDelTrabajadorEnCentroAsync</c>, a igual hora efectiva la
/// salida corregida prevalece sobre su entrada aunque también haya retrocedido el reloj del servidor. Después desempatan
/// la hora de registro y el Id. Una entrada anterior sin salida, con otra posterior del mismo Trabajador, no cuenta: es la bitácora la que la señala
/// «Sin salida», y el Trabajador no está dos veces dentro. Precondición: el llamador ya comprobó la capacidad y el alcance del
/// Centro; aquí no se vuelve a decidir quién puede verlo, y por eso nada de él (ni su nombre) se lee antes.
/// </summary>
public static class PresentesAhora
{
    public static IQueryable<RegistroAcceso> EntradasAbiertas(IBitacoraAccesoQueryContext bitacora, Guid centroId,
        DateTime? hastaUtc = null)
    {
        var registros = bitacora.RegistrosAcceso.MovimientosEfectivos().Where(r => r.CentroId == centroId);
        if (hastaUtc is { } corte)
            registros = registros.Where(r => r.OcurridoEnUtc <= corte);
        var ordenados = registros.MasRecientesPrimero();
        return registros.Where(r => r.Tipo == TipoRegistroAcceso.Entrada)
            .Where(e => e.Id == ordenados
                .Where(x => x.TenantOrigenId == e.TenantOrigenId && x.TrabajadorOrigenId == e.TrabajadorOrigenId)
                .Select(x => x.Id).First());
    }

    internal static async Task<PresentesAhoraDto> LeerAsync(
        IBitacoraAccesoQueryContext bitacora, ICentrosQueryContext centros, IQueryable<Empresa> empresas,
        Guid centroId, CancellationToken cancellationToken, bool enPorteria = false)
    {
        // Una asignación de portería o una cartera ya calculada pueden sobrevivir a la baja lógica del Centro.
        var centro = await centros.Centros.Where(c => c.Id == centroId && !c.EstaEliminado)
            .Select(c => new { c.Nombre }).FirstOrDefaultAsync(cancellationToken);
        if (centro is null)
            return PresentesAhoraDto.Vacio(centroId);

        var presentes = await EntradasAbiertas(bitacora, centroId)
            .Select(e => new { e.Id, e.SujetoNombre, e.EmpresaContratistaId, e.OcurridoEnUtc })
            .ToListAsync(cancellationToken);

        if (presentes.Count == 0)
            return new PresentesAhoraDto(centroId, centro.Nombre, 0, [], []);

        var empresaIds = presentes.Select(p => p.EmpresaContratistaId).Distinct().ToList();
        var razonesSociales = (await empresas
                .Where(e => empresaIds.Contains(e.Id))
                .Select(e => new { e.Id, e.RazonSocial })
                .ToListAsync(cancellationToken))
            .ToDictionary(e => e.Id, e => e.RazonSocial);

        string? Empresa(Guid id) => razonesSociales.GetValueOrDefault(id);

        var lista = presentes
            .Select(p => new PresenteAhoraDto(p.SujetoNombre, p.EmpresaContratistaId, Empresa(p.EmpresaContratistaId), p.OcurridoEnUtc)
            {
                EntradaParaSalidaManualId = enPorteria ? p.Id : null
            })
            .OrderBy(p => p.EmpresaContratista ?? string.Empty, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(p => p.EmpresaContratistaId)
            .ThenBy(p => p.Trabajador, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(p => p.EntradaUtc)
            .ToList();
        var recuento = lista
            .GroupBy(p => p.EmpresaContratistaId)
            .Select(g => new RecuentoPresentesEmpresaDto(g.Key, Empresa(g.Key), g.Count()))
            .OrderBy(r => r.EmpresaContratista ?? string.Empty, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(r => r.EmpresaContratistaId)
            .ToList();

        return new PresentesAhoraDto(centroId, centro.Nombre, lista.Count, recuento, lista);
    }
}

/// <summary>Quién está dentro del Centro ahora, para el Gestor CAE (AF-10, pestaña «Presentes ahora» y lista de evacuación).</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerPresentesAhoraDelCentroQuery(Guid CentroId) : IRequest<PresentesAhoraDto>;

/// <summary>
/// «Presentes ahora» del Centro para quien lee Inbound (D-3 a): <see cref="CapacidadInbound.LeerInbound"/> y el Centro dentro de la
/// Asignación de Cartera del actor (<c>CentroVisibleAsync</c>, el mismo alcance por el que el Cliente empresarial del Centro es
/// visible). Sin capacidad o con el Centro fuera de alcance, el resultado es vacío, sin decir cuál de las dos falla. Es consulta:
/// no cierra ninguna entrada. El cierre automático de las entradas sin salida no está construido (necesita decisión y un valor
/// nuevo de medio con migración): una entrada de ayer sin salida sigue presente hasta que alguien registre la salida.
/// </summary>
public class ObtenerPresentesAhoraDelCentroQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario)
    : IRequestHandler<ObtenerPresentesAhoraDelCentroQuery, PresentesAhoraDto>
{
    public async Task<PresentesAhoraDto> Handle(ObtenerPresentesAhoraDelCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return PresentesAhoraDto.Vacio(request.CentroId);

        var presentables = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresas.Empresas, alcanceDatos, usuario, cancellationToken);
        return await PresentesAhora.LeerAsync(bitacora, centros, presentables, request.CentroId, cancellationToken);
    }
}

/// <summary>Quién está dentro del Centro ahora, para la portería que lo opera (AF-10, D-3 a).</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerPresentesAhoraEnPorteriaQuery(Guid CentroId) : IRequest<PresentesAhoraDto>;

/// <summary>
/// «Presentes ahora» para el rol de control de acceso: <see cref="CapacidadInbound.ControlarAcceso"/> (que no implica
/// <see cref="CapacidadInbound.LeerInbound"/>) y el mismo criterio con el que opera la portería
/// (<c>ComprobadorCredencialEnCentro.PuedeOperarElCentroAsync</c>): sin <see cref="CapacidadInbound.ValidarInbound"/>, el Centro
/// que el Gestor CAE le asignó (<c>UsuarioControlAccesoCentro</c>), porque ese rol no tiene Asignación de Cartera; con ella (un
/// rol con escritura), el Centro dentro de su Asignación de Cartera. El usuario es el actual, nunca un parámetro. Sin capacidad,
/// sin usuario o con un Centro fuera de ese criterio, el resultado es vacío, sin decir cuál falla. Proyecta nombre, Empresa
/// contratista y hora de entrada, como la del Gestor CAE, con una diferencia autorizada: aquí la razón social sale siempre, sin
/// el ámbito de lectura de Empresas que <see cref="ObtenerPresentesAhoraDelCentroQueryHandler"/> aplica por la decisión A-2
/// (la portería identifica a quien entra). La excepción es de esta consulta, no del rol: la usa la pantalla de portería, que
/// solo admite el rol Control de acceso.
/// </summary>
public class ObtenerPresentesAhoraEnPorteriaQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerPresentesAhoraEnPorteriaQuery, PresentesAhoraDto>
{
    public async Task<PresentesAhoraDto> Handle(ObtenerPresentesAhoraEnPorteriaQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ControlarAcceso, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return PresentesAhoraDto.Vacio(request.CentroId);

        // Como ComprobadorCredencialEnCentro.PuedeOperarElCentroAsync: quien además puede validar (los roles con escritura, el Gestor
        // CAE) opera dentro de su Asignación de Cartera, y una fila de asignación de un rol anterior no se la salta; solo el rol de
        // control de acceso, sin ValidarInbound, queda acotado por el Centro asignado.
        var puede = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            ? await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken)
            : (await centrosAsignados.ObtenerDeUsuarioAsync(usuarioId, cancellationToken)).Any(a => a.CentroId == request.CentroId);
        if (!puede)
            return PresentesAhoraDto.Vacio(request.CentroId);

        return await PresentesAhora.LeerAsync(bitacora, centros, empresas.Empresas, request.CentroId, cancellationToken, enPorteria: true);
    }
}
