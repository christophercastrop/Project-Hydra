using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// Trabajadores de Empresas contratistas que coinciden con lo escrito en el buscador global, uno por Trabajador y Centro.
/// <paramref name="Termino"/> es parte del nombre o un DNI/NIE completo y válido, con la misma regla que
/// <see cref="BuscarGlobalQuery"/> (<see cref="DocumentoBuscado"/>): un documento parcial no se busca como documento.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record BuscarTrabajadoresConAccesoQuery(string Termino) : IRequest<TrabajadoresConAccesoDto>;

/// <param name="Trabajadores">Como mucho <see cref="BuscarTrabajadoresConAccesoQueryHandler.Limite"/> filas.</param>
/// <param name="HayMas">Hay más coincidencias que filas; nunca es cierto sin ninguna fila.</param>
public sealed record TrabajadoresConAccesoDto(IReadOnlyList<TrabajadorConAccesoDto> Trabajadores, bool HayMas)
{
    public static TrabajadoresConAccesoDto Vacio { get; } = new([], false);
}

/// <summary>
/// Sin documento de identidad, requisito, causa ni fecha. <see cref="PuedeEntrarHoy"/> es el mismo dato que «Aptos hoy» enseña a
/// todo el que lo lee, también con la proyección restringida.
/// </summary>
public sealed record TrabajadorConAccesoDto(
    Guid TrabajadorId, Guid CentroId, string Nombre, string? EmpresaContratista, string Centro, bool PuedeEntrarHoy);

/// <summary>
/// Busca entre los Trabajadores que salen hoy en «Aptos hoy» de los Centros que ve el actor. No decide quién sale ni quién puede
/// entrar: elige candidatos en la base por el nombre o el documento de sus evidencias Aceptadas, descarta los que no tienen la
/// asignación individual confirmada y vigente, y evalúa solo los que va a enseñar (y uno más, para saber si hay más) con la
/// evaluación por lotes de <see cref="ValoracionCumplimientoInbound.CargarCentrosAsync"/> y
/// <see cref="EvaluadorAptitudInbound.EvaluarDia"/>, la misma de <see cref="ObtenerAptosHoyDelCentroQueryHandler"/>.
///
/// <para>
/// La fila cita el nombre y la Empresa contratista del contrato más reciente que cuenta, como la proyección restringida de
/// «Aptos hoy», también para quien valida: citar los de un «No apto» delataría en qué contrato está. Una coincidencia que solo
/// está en una identidad anterior del Trabajador no da fila, porque la ficha del Centro tampoco la enseña.
/// </para>
///
/// <para>
/// Exige lo mismo que «Aptos hoy» (<see cref="CapacidadInbound.LeerInbound"/>, el lado de gestión, el Centro visible y el Cliente
/// empresarial del contrato dentro de la Asignación de Cartera) y además que el Centro no esté dado de baja, porque la fila lleva
/// a su ficha. Lo que falte da vacío, sin decir qué. Lee la copia de las evidencias del Tenant del Cliente empresarial y la
/// lectura de asignaciones confirmadas, las mismas fuentes que «Aptos hoy»: ninguna escribe traza.
/// </para>
/// </summary>
public sealed class BuscarTrabajadoresConAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual,
    IInvalidadorAlcance invalidador, ISender mediador)
    : IRequestHandler<BuscarTrabajadoresConAccesoQuery, TrabajadoresConAccesoDto>
{
    /// <summary>Filas que se enseñan, como cada categoría de <see cref="BuscarGlobalQuery"/>.</summary>
    public const int Limite = 5;

    private const int CandidatosPorTramo = 25;

    // shortcut: con más de 200 candidatos cuya asignación ya no está confirmada, los siguientes no se miran. Sirve para acotar el
    // coste de una pulsación; un nombre más completo los alcanza. Si molesta, filtrar la asignación dentro de la consulta.
    private const int MaximoDeTramos = 8;

    private sealed record Candidato(Guid TenantTecId, Guid TrabajadorId, Guid ContratoId, Guid CentroId);

    public async Task<TrabajadoresConAccesoDto> Handle(BuscarTrabajadoresConAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return TrabajadoresConAccesoDto.Vacio;

        var termino = request.Termino.Trim();
        if (termino.Length < 2)
            return TrabajadoresConAccesoDto.Vacio;

        var documento = DocumentoBuscado.Analizar(termino);
        if (documento is not null and not { EsValido: true, Tipo: TipoIdentificacion.Dni or TipoIdentificacion.Nie })
            return TrabajadoresConAccesoDto.Vacio;

        // El circuito vive mucho: la cartera se vuelve a leer en cada búsqueda.
        invalidador.Invalidar();
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return TrabajadoresConAccesoDto.Vacio;

        var dia = DiaDeNegocio.Hoy();
        var candidatos = Candidatos(await ContratosBuscablesAsync(tenantId, dia, cancellationToken), termino, documento?.Valor);
        var vistas = new HashSet<(Guid Trabajador, Guid Centro)>();
        var evaluados = new List<Evaluado>();
        for (var tramo = 0; tramo < MaximoDeTramos && evaluados.Count <= Limite; tramo++)
        {
            var leidos = await candidatos.Skip(tramo * CandidatosPorTramo).Take(CandidatosPorTramo).ToListAsync(cancellationToken);
            var parejas = (await ConfirmadosAsync(leidos, cancellationToken))
                .Select(c => (c.TrabajadorId, c.CentroId)).Where(vistas.Add).ToList();

            while (parejas.Count > 0 && evaluados.Count <= Limite)
            {
                var elegidas = parejas.Take(Limite + 1 - evaluados.Count).ToList();
                parejas.RemoveRange(0, elegidas.Count);
                evaluados.AddRange((await EvaluarAsync(elegidas, dia, cancellationToken))
                    .Where(e => Coincide(e.Identidad, termino, documento?.Valor)));
            }

            if (leidos.Count < CandidatosPorTramo)
                break;
        }

        var filas = await ConNombresAsync(evaluados.Take(Limite).ToList(), dia, cancellationToken);
        return new TrabajadoresConAccesoDto(filas, filas.Count > 0 && evaluados.Count > Limite);
    }

    private async Task<IQueryable<ContratoAcceso>> ContratosBuscablesAsync(Guid tenantId, DateOnly dia, CancellationToken cancellationToken)
    {
        var centrosVigentes = contratosContext.CentrosVigentes;
        var contratos = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.Estado == EstadoContratoAcceso.Activo)
                .Where(ContratoAcceso.EstaVigenteEn(dia))
                .Where(c => centrosVigentes.Contains(c.CentroId)),
            alcanceDatos, cancellationToken);
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        return centrosVisibles is null ? contratos : contratos.Where(c => centrosVisibles.Contains(c.CentroId));
    }

    private IQueryable<Candidato> Candidatos(IQueryable<ContratoAcceso> contratos, string termino, string? documento)
    {
        var terminoMayus = termino.ToUpperInvariant();
        // La evidencia guarda el documento como se escribió: puede llevar separadores y un DNI de siete cifras sin el cero inicial.
        string[] formas = documento is null ? [] : documento[0] == '0' ? [documento, documento[1..]] : [documento];
        var evidencias = evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => e.Estado == EstadoEvidenciaInbound.Aceptada && e.TrabajadorOrigenId != null);
        evidencias = documento is null
            ? evidencias.Where(e => e.SujetoNombre.ToUpper().Contains(terminoMayus))
            : evidencias.Where(e => e.SujetoDocumentoIdentidad != null
                && formas.Contains(e.SujetoDocumentoIdentidad.ToUpper().Replace("-", "").Replace(".", "").Replace(" ", "")));

        return evidencias
            .Join(contratos, e => e.ContratoAccesoId, c => c.Id, (e, c) => new
            {
                e.TenantOrigenId,
                TrabajadorId = e.TrabajadorOrigenId!.Value,
                e.ContratoAccesoId,
                c.CentroId,
                e.SujetoNombre
            })
            .GroupBy(x => new { x.TenantOrigenId, x.TrabajadorId, x.ContratoAccesoId, x.CentroId })
            .Select(g => new { g.Key, Nombre = g.Min(x => x.SujetoNombre) })
            .OrderBy(x => x.Nombre).ThenBy(x => x.Key.TrabajadorId).ThenBy(x => x.Key.CentroId).ThenBy(x => x.Key.ContratoAccesoId)
            .Select(x => new Candidato(x.Key.TenantOrigenId, x.Key.TrabajadorId, x.Key.ContratoAccesoId, x.Key.CentroId));
    }

    private async Task<IReadOnlyList<Candidato>> ConfirmadosAsync(List<Candidato> candidatos, CancellationToken cancellationToken)
    {
        var centroDelContrato = candidatos.Select(c => (c.ContratoId, c.CentroId)).Distinct().ToDictionary(c => c.ContratoId, c => c.CentroId);
        var trabajadores = candidatos.Select(c => c.TrabajadorId).Distinct().Take(2).ToList();
        var confirmadas = await ValoradorRequisitoInbound.AsignacionesDelLoteAsync(
            contratosContext, candidatos.Select(c => (c.TenantTecId, c.ContratoId)), trabajadores.Count == 1 ? trabajadores[0] : null,
            id => centroDelContrato[id], cancellationToken);
        return candidatos.Where(c => confirmadas.Contains((c.TenantTecId, c.TrabajadorId, c.ContratoId, c.CentroId))).ToList();
    }

    private sealed record Evaluado(Guid CentroId, ContratoAcceso Contrato, EvidenciaInbound Identidad, bool PuedeEntrar);

    private async Task<IReadOnlyList<Evaluado>> EvaluarAsync(
        IReadOnlyList<(Guid TrabajadorId, Guid CentroId)> parejas, DateOnly dia, CancellationToken cancellationToken)
    {
        var reemisiones = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();
        var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos,
            parejas.Select(p => p.CentroId).Distinct().ToList(), dia, cancellationToken, reemisiones: reemisiones,
            soloTrabajadores: parejas.Select(p => p.TrabajadorId).Distinct().ToList());
        var porPareja = centros.SelectMany(centro => EvaluadorAptitudInbound.EvaluarDia(
                centro.Contratos, dia, centro.Exigencias, centro.Evidencias, centro.NoAptosDelCentro, reemisiones, null, cancellationToken)
                .Trabajadores.Select(t => (Clave: (t.Dto.TrabajadorId, centro.CentroId), Trabajador: t)))
            .ToDictionary(x => x.Clave, x => x.Trabajador);

        return parejas.Where(porPareja.ContainsKey).Select(p => (p.CentroId, Trabajador: porPareja[p]))
            .Select(x => new Evaluado(x.CentroId, x.Trabajador.ContratoMasReciente, x.Trabajador.IdentidadMasReciente,
                x.Trabajador.Dto.Estado is EstadoAptitudInbound.Apto or EstadoAptitudInbound.EnTolerancia))
            .ToList();
    }

    private static bool Coincide(EvidenciaInbound identidad, string termino, string? documento) => documento is null
        ? identidad.SujetoNombre.ToUpperInvariant().Contains(termino.ToUpperInvariant(), StringComparison.Ordinal)
        : ValidadorIdentificacion.Normalizar(identidad.SujetoDocumentoIdentidad) == documento;

    // Los nombres salen de la misma lectura que usa la ficha, con su ámbito: una Empresa contratista que el actor no puede ver
    // queda sin nombre y un Centro sin nombre no da fila.
    private async Task<IReadOnlyList<TrabajadorConAccesoDto>> ConNombresAsync(
        IReadOnlyList<Evaluado> evaluados, DateOnly dia, CancellationToken cancellationToken)
    {
        if (evaluados.Count == 0)
            return [];

        var datos = (await mediador.Send(new ObtenerDatosDeFilasContratoAccesoQuery(evaluados.Select(e => e.Contrato.Id).Distinct().ToList())
        {
            IncluirNombresDeParticipaciones = true
        }, cancellationToken)).ToDictionary(d => d.ContratoAccesoId);

        var filas = new List<TrabajadorConAccesoDto>();
        foreach (var evaluado in evaluados)
        {
            if (datos.GetValueOrDefault(evaluado.Contrato.Id) is not { CentroNombre: { } centro } fila)
                continue;

            var participacion = evaluado.Contrato.ParticipacionVigenteDe(evaluado.Identidad.TenantOrigenId, dia);
            filas.Add(new TrabajadorConAccesoDto(
                evaluado.Identidad.TrabajadorOrigenId!.Value, evaluado.CentroId, evaluado.Identidad.SujetoNombre,
                participacion is null ? null : fila.NombresPorParticipacion?.GetValueOrDefault(participacion.Id),
                centro, evaluado.PuedeEntrar));
        }

        return filas;
    }
}