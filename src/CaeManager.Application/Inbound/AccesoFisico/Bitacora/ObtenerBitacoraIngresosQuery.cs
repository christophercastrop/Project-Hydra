using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Runtime.CompilerServices;

namespace CaeManager.Application.Inbound.AccesoFisico.Bitacora;

/// <param name="Trabajador">Texto que contiene el nombre del Trabajador (sin distinguir mayúsculas).</param>
/// <param name="Desde">Primer día de negocio (hora peninsular) de la entrada, incluido. Obligatorio salvo con <see cref="SoloOpciones"/>.</param>
/// <param name="Hasta">Último día de negocio de la entrada, incluido. Obligatorio salvo con <see cref="SoloOpciones"/>.</param>
/// <param name="ConRecuentos">Calcula las entradas sin salida del universo; la exportación no lo necesita.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerBitacoraIngresosQuery(
    Guid? CentroId = null, Guid? EmpresaContratistaId = null, string? Trabajador = null,
    DateOnly? Desde = null, DateOnly? Hasta = null, int Pagina = 1, int TamanoPagina = 25, bool ConRecuentos = true)
    : IRequest<BitacoraIngresosDto>
{
    /// <summary>Solo los valores distintos de los filtros de todos los ingresos visibles, sin paginar.</summary>
    public bool SoloOpciones { get; init; }

    /// <summary>
    /// Todas las filas en una sola lectura, sin página ni recuento: lo pide la descarga. Se leen por lotes dentro de una misma
    /// instantánea de la base, así que lo que la portería registre mientras tanto no repite, quita ni cierra ninguna fila. Con
    /// más filas que este máximo, la lectura falla en vez de entregar una parte.
    /// </summary>
    public int? MaximoSinPaginar { get; init; }

    /// <summary>
    /// ¿Acotan las dos fechas la lectura? Los extremos del calendario no acotan nada (el handler los ignora), así que cuentan
    /// como una fecha sin poner.
    /// </summary>
    public static bool RangoCompleto(DateOnly? desde, DateOnly? hasta) =>
        desde is { } d && d > DateOnly.MinValue && hasta is { } h && h < DateOnly.MaxValue;

    /// <summary>Días que puede abarcar una consulta, los dos extremos incluidos: los del informe de permanencia.</summary>
    public const int DiasMaximos = ObtenerInformePermanenciaQueryHandler.DiasMaximos;

    /// <summary>¿Pasa el rango de <see cref="DiasMaximos"/>? Sin las dos fechas no hay rango que medir.</summary>
    public static bool RangoDemasiadoAmplio(DateOnly? desde, DateOnly? hasta) =>
        desde is { } d && hasta is { } h && h.DayNumber - d.DayNumber >= DiasMaximos;
}

/// <summary>
/// Sin las dos fechas, o con un rango de más de <see cref="ObtenerBitacoraIngresosQuery.DiasMaximos"/> días, se rechaza antes de
/// leer nada, venga de la pantalla o de una descarga. La pantalla también acota las opciones al periodo efectivo.
/// Las consultas independientes de opciones admiten fechas opcionales porque no emparejan entradas y salidas.
/// </summary>
public class ObtenerBitacoraIngresosQueryValidator : AbstractValidator<ObtenerBitacoraIngresosQuery>
{
    public ObtenerBitacoraIngresosQueryValidator()
    {
        RuleFor(q => q)
            .Must(q => q.SoloOpciones || ObtenerBitacoraIngresosQuery.RangoCompleto(q.Desde, q.Hasta))
            .WithName("Desde")
            .WithMessage("Indica las fechas Desde y Hasta.");
        RuleFor(q => q)
            .Must(q => q.SoloOpciones || !ObtenerBitacoraIngresosQuery.RangoDemasiadoAmplio(q.Desde, q.Hasta))
            .WithName("Hasta")
            .WithMessage($"El rango no puede abarcar más de {ObtenerBitacoraIngresosQuery.DiasMaximos} días.");
    }
}

/// <summary>
/// Un ingreso de la bitácora: una entrada y, si la hay, su salida. Solo el nombre del Trabajador (la instantánea del registro):
/// ni documento, ni veredicto, ni quién registró (minimización, § 4 del plan de control de acceso físico). Del medio de registro
/// solo se dice si la salida se registró sin carné (decisión del 2026-12-24).
/// </summary>
public sealed record IngresoBitacoraDto
{
    public Guid EntradaId { get; init; }
    public DateTime EntradaUtc { get; init; }
    public DateTime? SalidaUtc { get; init; }
    /// <summary>La salida emparejada la registró la portería desde la lista de quién está dentro, sin leer un carné.</summary>
    public bool SalidaSinCarne { get; init; }
    public string Trabajador { get; init; } = string.Empty;
    /// <summary>Identidad del Trabajador (Tenant TEC y Trabajador de origen) para agrupar sin fiarse del nombre; no sale de Application (minimización).</summary>
    internal Guid TenantOrigenId { get; init; }
    internal Guid TrabajadorOrigenId { get; init; }
    internal Guid CredencialId { get; init; }
    public Guid EmpresaContratistaId { get; init; }
    public string? EmpresaContratista { get; init; }
    public Guid CentroId { get; init; }
    public string? Centro { get; init; }
}

public sealed record OpcionFiltroBitacoraDto(Guid Id, string? Nombre);

public sealed record BitacoraIngresosDto(ResultadoPaginado<IngresoBitacoraDto> Ingresos, int EntradasSinSalida)
{
    public IReadOnlyList<OpcionFiltroBitacoraDto> Centros { get; init; } = [];
    public IReadOnlyList<OpcionFiltroBitacoraDto> EmpresasContratistas { get; init; } = [];
}

/// <summary>
/// Bitácora de ingresos del Tenant TCE (AF-08, tarjeta 43), paginada en la base. Cada fila es una entrada; su salida es la
/// primera salida posterior del mismo Trabajador en el mismo Centro si no media otra entrada. Sin esa
/// salida, la fila sale «Sin salida». Una salida sin entrada abierta no tiene fila: el comando de AF-06b no la admite.
///
/// <para>
/// <b>Autorización.</b> <see cref="CapacidadInbound.LeerInbound"/> (el rol de control de acceso no la tiene) y la Asignación de
/// Cartera con el criterio de <see cref="ContratoAccesoAutorizacion.VisibleAsync"/>: el Cliente empresarial del contrato de acceso
/// de la entrada está entre los visibles. Sin capacidad, la bitácora sale vacía sin decir por qué. El total, las entradas sin
/// salida, la página, la exportación y las opciones de los filtros de Centro y Empresa contratista salen de la misma consulta (<see cref="Universo"/>).
/// </para>
/// </summary>
public class ObtenerBitacoraIngresosQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    IContratosAccesoQueryContext contratos,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario)
    : IRequestHandler<ObtenerBitacoraIngresosQuery, BitacoraIngresosDto>
{
    public const int TamanoPaginaMaximo = 500;

    public async Task<BitacoraIngresosDto> Handle(ObtenerBitacoraIngresosQuery request, CancellationToken cancellationToken)
    {
        var tamano = Math.Clamp(request.TamanoPagina, 1, TamanoPaginaMaximo);
        // Con el techo, el desplazamiento (pagina - 1) * tamano no desborda un int.
        var pagina = Math.Clamp(request.Pagina, 1, int.MaxValue / tamano);

        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>([], 0, pagina, tamano), 0);

        if (request.MaximoSinPaginar is { } maximo)
        {
            var filas = await contratos.EnInstantaneaDeLecturaAsync(ct => LeerTodosAsync(request, maximo, ct), cancellationToken);
            return new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>(filas, filas.Count, 1, Math.Max(filas.Count, 1)), 0);
        }

        // La portería puede registrar una salida entre el total, la página y el recuento de entradas abiertas.
        // Incluso si la página queda vacía, los dos recuentos corresponden al mismo instante.
        return await contratos.EnInstantaneaDeLecturaAsync(
            ct => LeerPaginaUOpcionesAsync(request, pagina, tamano, ct), cancellationToken);
    }

    private async Task<BitacoraIngresosDto> LeerPaginaUOpcionesAsync(
        ObtenerBitacoraIngresosQuery request, int pagina, int tamano, CancellationToken cancellationToken)
    {
        // La Asignación de Cartera pudo cambiar desde la consulta anterior o entre dos intentos.
        (alcanceDatos as IInvalidadorAlcance)?.Invalidar();
        var (universo, presentables) = await UniversoVisibleAsync(
            bitacora, contratos, centros, empresas, alcanceDatos, usuario, request, cancellationToken);
        if (request.SoloOpciones)
        {
            // El DISTINCT solo incluye los Id de las entradas. La opción de Empresa se conserva
            // aunque su razón social no sea visible, igual que la fila de la bitácora.
            var centroIds = universo.Select(i => i.CentroId).Distinct();
            var empresaIds = universo.Select(i => i.EmpresaContratistaId).Distinct();
            var centrosVisibles = await centros.Centros.Where(c => centroIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Nombre })
                .ToListAsync(cancellationToken);
            var opcionesEmpresa = await (
                from id in empresaIds
                join empresa in presentables on id equals empresa.Id into coincidencias
                from empresa in coincidencias.DefaultIfEmpty()
                select new OpcionFiltroBitacoraDto(id, empresa == null ? null : empresa.RazonSocial))
                .ToListAsync(cancellationToken);
            return new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>([], 0, pagina, tamano), 0)
            {
                Centros = centrosVisibles.Select(o => new OpcionFiltroBitacoraDto(o.Id, o.Nombre)).ToList(),
                EmpresasContratistas = opcionesEmpresa,
            };
        }

        var total = await universo.CountAsync(cancellationToken);
        var elementos = await universo
            .OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId)
            .Skip((pagina - 1) * tamano).Take(tamano)
            .ToListAsync(cancellationToken);
        var sinSalida = request.ConRecuentos ? await universo.CountAsync(i => i.SalidaUtc == null, cancellationToken) : 0;

        return new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>(elementos, total, pagina, tamano), sinSalida);
    }

    private async Task<List<IngresoBitacoraDto>> LeerTodosAsync(
        ObtenerBitacoraIngresosQuery request, int maximo, CancellationToken cancellationToken)
    {
        // Cada intento vuelve a leer la Asignación de Cartera en la misma instantánea que los ingresos.
        (alcanceDatos as IInvalidadorAlcance)?.Invalidar();
        var (universo, _) = await UniversoVisibleAsync(
            bitacora, contratos, centros, empresas, alcanceDatos, usuario, request, cancellationToken);
        var filas = new List<IngresoBitacoraDto>();
        await foreach (var ingreso in LeerPorLotesAsync(universo, cancellationToken))
        {
            if (filas.Count == maximo)
                throw new InvalidOperationException(
                    $"La exportación supera el máximo de {maximo} filas. Acota el filtro antes de exportar.");
            filas.Add(ingreso);
        }

        return filas;
    }

    // Con reintentos EF puede almacenar el resultado de cada consulta, incluso al enumerar de forma asíncrona.
    // El cursor sigue el orden de la bitácora y distingue entradas del mismo instante sin usar desplazamientos.
    internal static async IAsyncEnumerable<IngresoBitacoraDto> LeerPorLotesAsync(
        IQueryable<IngresoBitacoraDto> universo, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int tamano = 512;
        var restantes = universo;
        while (true)
        {
            var lote = restantes.OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId).Take(tamano);
            var leidos = 0;
            IngresoBitacoraDto? ultimo = null;
            await foreach (var ingreso in lote.AsAsyncEnumerable().WithCancellation(cancellationToken))
            {
                ultimo = ingreso;
                leidos++;
                yield return ingreso;
            }

            if (leidos < tamano || ultimo is null)
                yield break;

            var fecha = ultimo.EntradaUtc;
            var id = ultimo.EntradaId;
            restantes = universo.Where(i => i.EntradaUtc <= fecha
                && (i.EntradaUtc < fecha || (i.EntradaUtc == fecha && i.EntradaId.CompareTo(id) < 0)));
        }
    }

    /// <summary>
    /// El universo de la bitácora acotado por la Asignación de Cartera. Lo comparten la bitácora y el informe de permanencia
    /// (AF-11): una sola definición de qué es un ingreso, cómo se empareja con su salida y a quién se le muestra. La capacidad
    /// la comprueba cada handler antes de llegar aquí.
    /// </summary>
    internal static async Task<(IQueryable<IngresoBitacoraDto> Ingresos, IQueryable<Empresa> Empresas)> UniversoVisibleAsync(
        IBitacoraAccesoQueryContext bitacora, IContratosAccesoQueryContext contratos, ICentrosQueryContext centros,
        IEmpresasQueryContext empresas, IAlcanceDatosService alcanceDatos, ICurrentUserService usuario,
        ObtenerBitacoraIngresosQuery request, CancellationToken cancellationToken)
    {
        var presentables = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresas.Empresas, alcanceDatos, usuario, cancellationToken);
        var clientesEmpresariales = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        return (Universo(bitacora, contratos, centros, presentables, request, clientesEmpresariales), presentables);
    }

    private static IQueryable<IngresoBitacoraDto> Universo(
        IBitacoraAccesoQueryContext bitacora, IContratosAccesoQueryContext contratos, ICentrosQueryContext centros,
        IQueryable<Empresa> empresas, ObtenerBitacoraIngresosQuery request, IReadOnlyList<Guid>? clientesEmpresarialesVisibles)
    {
        var registros = bitacora.RegistrosAcceso.MovimientosEfectivos();
        var entradas = registros.Where(r => r.Tipo == TipoRegistroAcceso.Entrada);

        if (clientesEmpresarialesVisibles is not null)
            entradas = entradas.Where(r => contratos.ContratosAcceso
                .Any(c => c.Id == r.ContratoAccesoId && clientesEmpresarialesVisibles.Contains(c.ClienteEmpresarialId)));

        if (request.CentroId is { } centroId)
            entradas = entradas.Where(r => r.CentroId == centroId);
        if (request.EmpresaContratistaId is { } empresaId)
            entradas = entradas.Where(r => r.EmpresaContratistaId == empresaId);
        if (!string.IsNullOrWhiteSpace(request.Trabajador))
        {
            var texto = request.Trabajador.Trim().ToUpper();
            entradas = entradas.Where(r => r.SujetoNombre.ToUpper().Contains(texto));
        }
        // Los extremos del calendario no acotan nada: sin ellos, 0001-01-01 o 9999-12-31 por query string darían un 500 al
        // convertir a UTC o al sumar el día siguiente.
        if (request.Desde is { } desde && desde > DateOnly.MinValue)
        {
            var inicio = DiaDeNegocio.InicioEnUtc(desde);
            entradas = entradas.Where(r => r.OcurridoEnUtc >= inicio);
        }
        if (request.Hasta is { } hasta && hasta < DateOnly.MaxValue)
        {
            var fin = DiaDeNegocio.InicioEnUtc(hasta.AddDays(1));
            entradas = entradas.Where(r => r.OcurridoEnUtc < fin);
        }

        // El movimiento inmediatamente posterior decide el emparejado. Otra entrada deja esta sin salida,
        // incluso si ambas ocurrieron en el mismo microsegundo o los filtros ocultan la segunda.
        var cronologia = registros.MasRecientesPrimero().Reverse();
        return entradas.Select(e => new IngresoBitacoraDto
        {
            EntradaId = e.Id,
            EntradaUtc = e.OcurridoEnUtc,
            SalidaUtc = cronologia
                .Where(x => x.CentroId == e.CentroId && x.TenantOrigenId == e.TenantOrigenId && x.TrabajadorOrigenId == e.TrabajadorOrigenId)
                .Where(x => x.OcurridoEnUtc >= e.OcurridoEnUtc)
                .Where(x => x.OcurridoEnUtc > e.OcurridoEnUtc || (x.HoraCorregida != e.HoraCorregida
                    ? x.HoraCorregida
                    : x.RegistradoEnUtc != e.RegistradoEnUtc
                        ? x.RegistradoEnUtc > e.RegistradoEnUtc
                        : x.Id.CompareTo(e.Id) > 0))
                .Select(x => x.Tipo == TipoRegistroAcceso.Entrada ? (DateTime?)null : x.OcurridoEnUtc)
                .FirstOrDefault(),
            // El mismo movimiento que da SalidaUtc: los filtros y el orden tienen que ser idénticos.
            SalidaSinCarne = cronologia
                .Where(x => x.CentroId == e.CentroId && x.TenantOrigenId == e.TenantOrigenId && x.TrabajadorOrigenId == e.TrabajadorOrigenId)
                .Where(x => x.OcurridoEnUtc >= e.OcurridoEnUtc)
                .Where(x => x.OcurridoEnUtc > e.OcurridoEnUtc || (x.HoraCorregida != e.HoraCorregida
                    ? x.HoraCorregida
                    : x.RegistradoEnUtc != e.RegistradoEnUtc
                        ? x.RegistradoEnUtc > e.RegistradoEnUtc
                        : x.Id.CompareTo(e.Id) > 0))
                .Select(x => x.Tipo == TipoRegistroAcceso.Salida && x.Medio == MedioRegistroAcceso.Manual)
                .FirstOrDefault(),
            Trabajador = e.SujetoNombre,
            TenantOrigenId = e.TenantOrigenId,
            TrabajadorOrigenId = e.TrabajadorOrigenId,
            CredencialId = e.CredencialId,
            EmpresaContratistaId = e.EmpresaContratistaId,
            EmpresaContratista = empresas.Where(x => x.Id == e.EmpresaContratistaId).Select(x => x.RazonSocial).FirstOrDefault(),
            CentroId = e.CentroId,
            Centro = centros.Centros.Where(c => c.Id == e.CentroId).Select(c => c.Nombre).FirstOrDefault(),
        });
    }
}
