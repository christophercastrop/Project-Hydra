using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

/// <summary>
/// Un Trabajador presente ahora en el Centro (AF-10). Solo el nombre de la instantánea del registro, su Empresa contratista y
/// cuándo entró: ni documento, ni Id del Trabajador, ni quién registró (minimización, como la bitácora). El DNI parcial que
/// pide D-3 queda fuera: <c>RegistroAcceso</c> no guarda el documento y leerlo de la credencial exige un contexto de lectura que
/// no existe.
/// </summary>
public sealed record PresenteAhoraDto(string Trabajador, Guid EmpresaContratistaId, string? EmpresaContratista, DateTime EntradaUtc);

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
/// fila de su registro en él es una entrada. El orden es el del comando de salida (<c>UltimoDelTrabajadorEnCentroAsync</c>: hora
/// del evento y después hora de registro), así que quien tiene una entrada abierta que el comando admitiría cerrar es el que sale
/// aquí. Una entrada anterior sin salida, con otra posterior del mismo Trabajador, no cuenta: es la bitácora la que la señala
/// «Sin salida», y el Trabajador no está dos veces dentro. Precondición: el llamador ya comprobó la capacidad y el alcance del
/// Centro; aquí no se vuelve a decidir quién puede verlo, y por eso nada de él (ni su nombre) se lee antes.
/// </summary>
internal static class PresentesAhora
{
    public static async Task<PresentesAhoraDto> LeerAsync(
        IBitacoraAccesoQueryContext bitacora, ICentrosQueryContext centros, IEmpresasQueryContext empresas,
        Guid centroId, CancellationToken cancellationToken)
    {
        var registros = bitacora.RegistrosAcceso.Where(r => r.CentroId == centroId);
        // shortcut: sin el desempate por Id del comando de salida (Guid no se compara igual en memoria y en PostgreSQL); un empate
        // exacto de hora de evento y de registro entre dos filas del mismo Trabajador deja ambas candidatas y abajo sale una sola.
        // Revisar si aparece un caso real.
        var candidatas = await registros
            .Where(r => r.Tipo == TipoRegistroAcceso.Entrada)
            .Where(e => !registros.Any(x =>
                x.TenantOrigenId == e.TenantOrigenId && x.TrabajadorOrigenId == e.TrabajadorOrigenId
                && (x.OcurridoEnUtc > e.OcurridoEnUtc
                    || (x.OcurridoEnUtc == e.OcurridoEnUtc && x.RegistradoEnUtc > e.RegistradoEnUtc))))
            .Select(e => new Entrada(e.TenantOrigenId, e.TrabajadorOrigenId, e.SujetoNombre, e.EmpresaContratistaId, e.OcurridoEnUtc, e.RegistradoEnUtc, e.Id))
            .ToListAsync(cancellationToken);

        var presentes = candidatas
            .GroupBy(c => (c.TenantOrigenId, c.TrabajadorOrigenId))
            .Select(g => g.OrderByDescending(c => c.OcurridoEnUtc).ThenByDescending(c => c.RegistradoEnUtc).ThenByDescending(c => c.Id).First())
            .ToList();
        // El nombre se lee aquí, tras la capacidad y el alcance que ya comprobó el manejador, y también cuando no hay nadie dentro:
        // un Centro visible y vacío sale con su nombre y Total 0, no como el resultado vacío de quien no puede verlo.
        var nombreCentro = await centros.Centros.Where(c => c.Id == centroId).Select(c => c.Nombre).FirstOrDefaultAsync(cancellationToken);
        if (presentes.Count == 0)
            return new PresentesAhoraDto(centroId, nombreCentro, 0, [], []);

        var empresaIds = presentes.Select(p => p.EmpresaContratistaId).Distinct().ToList();
        var razonesSociales = (await empresas.Empresas
                .Where(e => empresaIds.Contains(e.Id))
                .Select(e => new { e.Id, e.RazonSocial })
                .ToListAsync(cancellationToken))
            .ToDictionary(e => e.Id, e => e.RazonSocial);

        string? Empresa(Guid id) => razonesSociales.GetValueOrDefault(id);

        var lista = presentes
            .Select(p => new PresenteAhoraDto(p.SujetoNombre, p.EmpresaContratistaId, Empresa(p.EmpresaContratistaId), p.OcurridoEnUtc))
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

        return new PresentesAhoraDto(centroId, nombreCentro, lista.Count, recuento, lista);
    }

    private sealed record Entrada(
        Guid TenantOrigenId, Guid TrabajadorOrigenId, string SujetoNombre, Guid EmpresaContratistaId,
        DateTime OcurridoEnUtc, DateTime RegistradoEnUtc, Guid Id);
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
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerPresentesAhoraDelCentroQuery, PresentesAhoraDto>
{
    public async Task<PresentesAhoraDto> Handle(ObtenerPresentesAhoraDelCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return PresentesAhoraDto.Vacio(request.CentroId);

        return await PresentesAhora.LeerAsync(bitacora, centros, empresas, request.CentroId, cancellationToken);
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
/// sin usuario o con un Centro fuera de ese criterio, el resultado es vacío, sin decir cuál falla. La proyección es la misma que la del Gestor CAE (nombre, Empresa contratista y hora de entrada).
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

        return await PresentesAhora.LeerAsync(bitacora, centros, empresas, request.CentroId, cancellationToken);
    }
}
