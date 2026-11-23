using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Bitacora;

/// <param name="Trabajador">Texto que contiene el nombre del Trabajador (sin distinguir mayúsculas).</param>
/// <param name="Desde">Primer día de negocio (hora peninsular) de la entrada, incluido.</param>
/// <param name="Hasta">Último día de negocio de la entrada, incluido.</param>
/// <param name="ConRecuentos">Calcula las entradas sin salida del universo; la exportación no lo necesita.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerBitacoraIngresosQuery(
    Guid? CentroId = null, Guid? EmpresaContratistaId = null, string? Trabajador = null,
    DateOnly? Desde = null, DateOnly? Hasta = null, int Pagina = 1, int TamanoPagina = 25, bool ConRecuentos = true)
    : IRequest<BitacoraIngresosDto>;

/// <summary>
/// Un ingreso de la bitácora: una entrada y, si la hay, su salida. Solo el nombre del Trabajador (la instantánea del registro):
/// ni documento, ni veredicto, ni quién registró (minimización, § 4 del plan de control de acceso físico).
/// </summary>
public sealed record IngresoBitacoraDto
{
    public Guid EntradaId { get; init; }
    public DateTime EntradaUtc { get; init; }
    public DateTime? SalidaUtc { get; init; }
    public string Trabajador { get; init; } = string.Empty;
    public Guid EmpresaContratistaId { get; init; }
    public string? EmpresaContratista { get; init; }
    public Guid CentroId { get; init; }
    public string? Centro { get; init; }
}

public sealed record BitacoraIngresosDto(ResultadoPaginado<IngresoBitacoraDto> Ingresos, int EntradasSinSalida);

/// <summary>
/// Bitácora de ingresos del Tenant TCE (AF-08, tarjeta 43), paginada en la base. Cada fila es una entrada; su salida es la
/// primera salida del mismo Trabajador en el mismo Centro, no anterior a la entrada y sin otra entrada entre las dos. Sin esa
/// salida, la fila sale «Sin salida». Una salida sin entrada abierta no tiene fila: el comando de AF-06b no la admite.
///
/// <para>
/// <b>Autorización.</b> <see cref="CapacidadInbound.LeerInbound"/> (el rol de control de acceso no la tiene) y la Asignación de
/// Cartera con el criterio de <see cref="ContratoAccesoAutorizacion.VisibleAsync"/>: el Cliente empresarial del contrato de acceso
/// de la entrada está entre los visibles. Sin capacidad, la bitácora sale vacía sin decir por qué. El total, las entradas sin
/// salida, la página y la exportación salen de la misma consulta (<see cref="Universo"/>).
/// </para>
/// </summary>
public class ObtenerBitacoraIngresosQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    IContratosAccesoQueryContext contratos,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerBitacoraIngresosQuery, BitacoraIngresosDto>
{
    public const int TamanoPaginaMaximo = 500;

    public async Task<BitacoraIngresosDto> Handle(ObtenerBitacoraIngresosQuery request, CancellationToken cancellationToken)
    {
        var pagina = Math.Max(1, request.Pagina);
        var tamano = Math.Clamp(request.TamanoPagina, 1, TamanoPaginaMaximo);

        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>([], 0, pagina, tamano), 0);

        var universo = Universo(request, await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken));

        var total = await universo.CountAsync(cancellationToken);
        var elementos = await universo
            .OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId)
            .Skip((pagina - 1) * tamano).Take(tamano)
            .ToListAsync(cancellationToken);
        var sinSalida = request.ConRecuentos ? await universo.CountAsync(i => i.SalidaUtc == null, cancellationToken) : 0;

        return new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>(elementos, total, pagina, tamano), sinSalida);
    }

    private IQueryable<IngresoBitacoraDto> Universo(ObtenerBitacoraIngresosQuery request, IReadOnlyList<Guid>? clienteIdsVisibles)
    {
        var registros = bitacora.RegistrosAcceso;
        var entradas = registros.Where(r => r.Tipo == TipoRegistroAcceso.Entrada);

        if (clienteIdsVisibles is not null)
            entradas = entradas.Where(r => contratos.ContratosAcceso
                .Any(c => c.Id == r.ContratoAccesoId && clienteIdsVisibles.Contains(c.ClienteEmpresarialId)));

        if (request.CentroId is { } centroId)
            entradas = entradas.Where(r => r.CentroId == centroId);
        if (request.EmpresaContratistaId is { } empresaId)
            entradas = entradas.Where(r => r.EmpresaContratistaId == empresaId);
        if (!string.IsNullOrWhiteSpace(request.Trabajador))
        {
            var texto = request.Trabajador.Trim().ToUpper();
            entradas = entradas.Where(r => r.SujetoNombre.ToUpper().Contains(texto));
        }
        if (request.Desde is { } desde)
        {
            var inicio = DiaDeNegocio.InicioEnUtc(desde);
            entradas = entradas.Where(r => r.OcurridoEnUtc >= inicio);
        }
        if (request.Hasta is { } hasta)
        {
            var fin = DiaDeNegocio.InicioEnUtc(hasta.AddDays(1));
            entradas = entradas.Where(r => r.OcurridoEnUtc < fin);
        }

        return entradas.Select(e => new IngresoBitacoraDto
        {
            EntradaId = e.Id,
            EntradaUtc = e.OcurridoEnUtc,
            SalidaUtc = registros
                .Where(s => s.Tipo != TipoRegistroAcceso.Entrada
                            && s.CentroId == e.CentroId && s.TenantOrigenId == e.TenantOrigenId && s.TrabajadorOrigenId == e.TrabajadorOrigenId
                            && s.OcurridoEnUtc >= e.OcurridoEnUtc
                            && !registros.Any(x => x.Tipo == TipoRegistroAcceso.Entrada
                                                   && x.CentroId == e.CentroId && x.TenantOrigenId == e.TenantOrigenId
                                                   && x.TrabajadorOrigenId == e.TrabajadorOrigenId
                                                   && x.OcurridoEnUtc > e.OcurridoEnUtc && x.OcurridoEnUtc <= s.OcurridoEnUtc))
                .Min(s => (DateTime?)s.OcurridoEnUtc),
            Trabajador = e.SujetoNombre,
            EmpresaContratistaId = e.EmpresaContratistaId,
            EmpresaContratista = empresas.Empresas.Where(x => x.Id == e.EmpresaContratistaId).Select(x => x.RazonSocial).FirstOrDefault(),
            CentroId = e.CentroId,
            Centro = centros.Centros.Where(c => c.Id == e.CentroId).Select(c => c.Nombre).FirstOrDefault(),
        });
    }
}
