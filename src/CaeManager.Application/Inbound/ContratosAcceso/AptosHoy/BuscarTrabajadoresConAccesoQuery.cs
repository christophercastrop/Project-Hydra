using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.PerfilesTrabajador;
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
/// Buscar por nombre pide <see cref="CapacidadInbound.LeerInbound"/>; buscar por documento, además,
/// <see cref="CapacidadInbound.ValidarInbound"/>.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record BuscarTrabajadoresConAccesoQuery(string Termino) : IRequest<TrabajadoresConAccesoDto>;

/// <param name="Trabajadores">Como mucho <see cref="BuscarTrabajadoresConAccesoQueryHandler.Limite"/> filas.</param>
/// <param name="HayMas">Hay más coincidencias que filas; nunca es cierto sin ninguna fila.</param>
public sealed record TrabajadoresConAccesoDto(IReadOnlyList<TrabajadorConAccesoDto> Trabajadores, bool HayMas)
{
    /// <summary>Había más candidatos de los que se miran en una búsqueda: puede faltar alguien, también sin ninguna fila.</summary>
    public bool Incompleta { get; init; }

    /// <summary>
    /// Se escribió un DNI/NIE completo y el actor solo puede buscar por nombre. Depende de su rol y del formato de lo escrito,
    /// nunca de los datos: no se consulta nada.
    /// </summary>
    public bool SoloPorNombre { get; init; }

    public static TrabajadoresConAccesoDto Vacio { get; } = new([], false);
}

/// <summary>
/// Sin documento de identidad, requisito, causa ni fecha. Con plantillas individuales activas, solo se puede
/// confirmar «No apto». Un estado nulo remite a la ficha del Centro para valorar el Perfil del Trabajador.
/// Sin esas plantillas, «en tolerancia» se muestra como apto a quien no tiene <see cref="CapacidadInbound.ValidarInbound"/>.
/// </summary>
public sealed record TrabajadorConAccesoDto(
    Guid TrabajadorId, Guid CentroId, string Nombre, string? EmpresaContratista, string Centro, EstadoAptitudInbound? Estado);

/// <summary>
/// Busca entre los Trabajadores que salen hoy en «Aptos hoy» de los Centros que ve el actor. No decide quién sale ni quién puede
/// entrar: elige candidatos en la base por el nombre o el documento de sus evidencias Aceptadas, descarta los que no tienen la
/// asignación individual confirmada y vigente con la misma lectura con cotejo de identidad que usa «Aptos hoy» (la que conserva,
/// como no apto, a quien tiene la credencial emitida y ya no tiene ficha), y evalúa solo los que va a enseñar (y uno más) con la
/// evaluación por lotes de <see cref="ValoracionCumplimientoInbound.CargarCentrosAsync"/> y
/// <see cref="EvaluadorAptitudInbound.EvaluarDia"/>, la misma de <see cref="ObtenerAptosHoyDelCentroQueryHandler"/>.
///
/// <para>
/// La fila cita el nombre y la Empresa contratista que «Aptos hoy» enseña a ese mismo actor: a quien valida, los del contrato del
/// que sale el estado; a quien solo consulta, los del contrato más reciente que cuenta, porque citar los de un «No apto» delataría
/// en qué contrato está. Una coincidencia que solo está en otra identidad del Trabajador no da fila: la ficha tampoco la enseña.
/// </para>
///
/// <para>
/// Exige lo mismo que «Aptos hoy» (<see cref="CapacidadInbound.LeerInbound"/>, el lado de gestión, el Centro visible y el Cliente
/// empresarial del contrato dentro de la Asignación de Cartera) y además que el Centro no esté dado de baja, porque la fila lleva
/// a su ficha. Lo que falte da vacío, sin decir qué. Lee la copia de las evidencias del Tenant del Cliente empresarial y la
/// lectura de asignaciones confirmadas. La búsqueda no abre perfiles ni deja traza. La ficha y portería
/// sí aplican además los requisitos individuales del Perfil del Trabajador.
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

    // shortcut: con más de 200 candidatos cuya asignación ya no está confirmada, los siguientes no se miran y se dice
    // (Incompleta). Acota el coste de una pulsación; un nombre más completo los alcanza.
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

        Task<TrabajadoresConAccesoDto> LeerAsync(CancellationToken ct) =>
            BuscarEnTransaccionAsync(tenantId, termino, documento, ct);

        // En una transacción propia, la confirmación y la evaluación evitan FOR SHARE en el Tenant TEC.
        // Si el llamante ya abrió una transacción, conservamos su aislamiento, sus bloqueos y sus cambios.
        var resultado = contratosContext.HayTransaccionAbierta
            ? await LeerAsync(cancellationToken)
            : await contratosContext.EnInstantaneaDeLecturaAsync(LeerAsync, cancellationToken);

        // La conexión mantiene el Tenant propietario del inicio de la transacción aunque cambie la selección.
        return tenantActual.TenantId == tenantId ? resultado : TrabajadoresConAccesoDto.Vacio;
    }

    private async Task<TrabajadoresConAccesoDto> BuscarEnTransaccionAsync(
        Guid tenantId, string termino, DocumentoBuscado? documento, CancellationToken cancellationToken)
    {
        // El circuito vive mucho. La cartera se vuelve a leer en cada intento de la búsqueda.
        invalidador.Invalidar();
        if (tenantActual.TenantId != tenantId
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return TrabajadoresConAccesoDto.Vacio;

        var puedeValidar = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken);
        if (documento is not null && !puedeValidar)
            return TrabajadoresConAccesoDto.Vacio with { SoloPorNombre = true };

        var dia = DiaDeNegocio.Hoy();
        var candidatos = Candidatos(await ContratosBuscablesAsync(tenantId, dia, cancellationToken), termino, documento?.Valor);
        var vistas = new HashSet<(Guid Trabajador, Guid Centro)>();
        var evaluados = new List<Evaluado>();
        var quedan = true;
        for (var tramo = 0; quedan && tramo < MaximoDeTramos && evaluados.Count <= Limite; tramo++)
        {
            var leidos = await candidatos.Skip(tramo * CandidatosPorTramo).Take(CandidatosPorTramo).ToListAsync(cancellationToken);
            quedan = leidos.Count == CandidatosPorTramo;

            // Solo se adelanta el cotejo de candidatos que caben en las plazas restantes, incluida la fila de «hay más».
            // Si el mismo origen y Centro reaparecen, ya se comprobaron todos sus contratos del tramo.
            var consultados = new HashSet<(Guid Tec, Guid Centro)>();
            var confirmados = new HashSet<Candidato>();
            var pendientes = new Queue<Candidato>(leidos);
            while (pendientes.Count > 0 && evaluados.Count <= Limite)
            {
                var elegidas = new List<(Guid TrabajadorId, Guid CentroId)>();
                while (pendientes.Count > 0 && elegidas.Count <= Limite - evaluados.Count)
                {
                    var plazas = Limite + 1 - evaluados.Count - elegidas.Count;
                    var siguientes = new List<Candidato>();
                    while (siguientes.Count < plazas && pendientes.TryPeek(out var candidato))
                    {
                        // Si se confirma el primero, el recorrido individual omite los demás orígenes
                        // de la misma pareja. Esperar al resultado antes de consultar el siguiente.
                        if (siguientes.Any(c => c.TrabajadorId == candidato.TrabajadorId
                            && c.CentroId == candidato.CentroId && c.TenantTecId != candidato.TenantTecId))
                            break;
                        pendientes.Dequeue();
                        if (!vistas.Contains((candidato.TrabajadorId, candidato.CentroId)))
                            siguientes.Add(candidato);
                    }

                    var nuevos = siguientes.Select(c => (c.TenantTecId, c.CentroId)).Where(consultados.Add).ToHashSet();
                    if (nuevos.Count > 0)
                    {
                        var lote = leidos.Where(c => nuevos.Contains((c.TenantTecId, c.CentroId))).ToList();
                        confirmados.UnionWith(await ConfirmadosAsync(lote, cancellationToken));
                    }
                    foreach (var fila in siguientes)
                        if (confirmados.Contains(fila) && vistas.Add((fila.TrabajadorId, fila.CentroId)))
                            elegidas.Add((fila.TrabajadorId, fila.CentroId));
                }

                if (elegidas.Count > 0)
                    evaluados.AddRange((await EvaluarAsync(elegidas, puedeValidar, dia, cancellationToken))
                        .Where(e => Coincide(e.Identidad, termino, documento?.Valor)));
            }
        }

        var incompleta = quedan && evaluados.Count <= Limite
            && await candidatos.Skip(MaximoDeTramos * CandidatosPorTramo).AnyAsync(cancellationToken);
        if (tenantActual.TenantId != tenantId)
            return TrabajadoresConAccesoDto.Vacio;
        var filas = await ConNombresAsync(evaluados.Take(Limite).ToList(), tenantId, puedeValidar, dia, cancellationToken);
        return new TrabajadoresConAccesoDto(filas, filas.Count > 0 && evaluados.Count > Limite) { Incompleta = incompleta };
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
            .Where(EvidenciasInboundProyeccion.MuestraALaPersonaEnConsulta).Where(e => e.TrabajadorOrigenId != null);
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

    // Pedir las reemisiones elige la lectura con cotejo de identidad, la de «Aptos hoy»; las que decide la evaluación son las suyas.
    private async Task<IReadOnlySet<Candidato>> ConfirmadosAsync(List<Candidato> candidatos, CancellationToken cancellationToken)
    {
        var centroDelContrato = candidatos.Select(c => (c.ContratoId, c.CentroId)).Distinct().ToDictionary(c => c.ContratoId, c => c.CentroId);
        var confirmadas = await ValoradorRequisitoInbound.AsignacionesDelLoteAsync(
            contratosContext, candidatos.Select(c => (c.TenantTecId, c.ContratoId, (Guid?)c.TrabajadorId)), null,
            id => centroDelContrato[id], cancellationToken, new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>());
        return candidatos.Where(c => confirmadas.Contains((c.TenantTecId, c.TrabajadorId, c.ContratoId, c.CentroId))).ToHashSet();
    }

    private sealed record Evaluado(Guid CentroId, ContratoAcceso Contrato, IEvidenciaValorable Identidad, EstadoAptitudInbound Estado);

    private async Task<IReadOnlyList<Evaluado>> EvaluarAsync(
        IReadOnlyList<(Guid TrabajadorId, Guid CentroId)> parejas, bool puedeValidar, DateOnly dia, CancellationToken cancellationToken)
    {
        var reemisiones = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();
        var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos,
            parejas.Select(p => p.CentroId).Distinct().ToList(), dia, cancellationToken, reemisiones: reemisiones,
            soloTrabajadores: parejas.Select(p => p.TrabajadorId).Distinct().ToList());
        var porPareja = new Dictionary<(Guid TrabajadorId, Guid CentroId), Evaluado>();
        foreach (var centro in centros)
        {
            var evaluacion = EvaluadorAptitudInbound.EvaluarDia(
                centro.Contratos, dia, centro.Exigencias, centro.Evidencias, centro.AsignadosDeAptitud!, centro.ConclusionesDelCentro,
                reemisiones, null, cancellationToken);
            foreach (var trabajador in evaluacion.Trabajadores)
                porPareja[(trabajador.Dto.TrabajadorId, centro.CentroId)] = Citar(centro.CentroId, trabajador, evaluacion, puedeValidar);
        }

        return parejas.Where(porPareja.ContainsKey).Select(p => porPareja[p]).ToList();
    }

    private static Evaluado Citar(
        Guid centroId, AptitudTrabajadorEvaluada trabajador, EvaluacionAptitudCentro evaluacion, bool puedeValidar)
    {
        if (!puedeValidar)
            return new Evaluado(centroId, trabajador.ContratoMasReciente, trabajador.IdentidadMasReciente, trabajador.Dto.Estado);

        var fila = ObtenerAptosHoyDelCentroQueryHandler.CitarElContratoDelNoApto(trabajador.Dto, trabajador.ContratoOrigenAjenoId, evaluacion);
        return new Evaluado(centroId, evaluacion.ContratosPorId[fila.ContratoAccesoId],
            evaluacion.Identidades[(fila.TrabajadorId, fila.ContratoAccesoId)], fila.Estado);
    }

    private static bool Coincide(IEvidenciaValorable identidad, string termino, string? documento) => documento is null
        ? identidad.SujetoNombre.ToUpperInvariant().Contains(termino.ToUpperInvariant(), StringComparison.Ordinal)
        : ValidadorIdentificacion.Normalizar(identidad.SujetoDocumentoIdentidad) == documento;

    // Los nombres salen de la misma lectura que usa la ficha, con su ámbito: una Empresa contratista que el actor no puede ver
    // queda sin nombre y un Centro sin nombre no da fila.
    private async Task<IReadOnlyList<TrabajadorConAccesoDto>> ConNombresAsync(
        IReadOnlyList<Evaluado> evaluados, Guid tenantId, bool puedeValidar, DateOnly dia, CancellationToken cancellationToken)
    {
        if (evaluados.Count == 0)
            return [];

        var datos = (await mediador.Send(new ObtenerDatosDeFilasContratoAccesoQuery(evaluados.Select(e => e.Contrato.Id).Distinct().ToList())
        {
            IncluirNombresDeParticipaciones = true
        }, cancellationToken)).ToDictionary(d => d.ContratoAccesoId);

        // Los requisitos individuales solo añaden exigencias. Basta una consulta para toda la búsqueda.
        var consultarFicha = evaluados.Any(e => e.Estado != EstadoAptitudInbound.NoApto)
            && await PerfilesDelLote.HayPlantillasIndividualesAsync(
                plantillasContext.PlantillasRequisitos.Where(p => p.TenantId == tenantId), cancellationToken);
        var filas = new List<TrabajadorConAccesoDto>();
        foreach (var evaluado in evaluados)
        {
            if (datos.GetValueOrDefault(evaluado.Contrato.Id) is not { CentroNombre: { } centro } fila)
                continue;

            var participacion = evaluado.Contrato.ParticipacionVigenteDe(evaluado.Identidad.TenantOrigenId, dia);
            filas.Add(new TrabajadorConAccesoDto(
                evaluado.Identidad.TrabajadorOrigenId!.Value, evaluado.CentroId, evaluado.Identidad.SujetoNombre,
                participacion is null ? null : fila.NombresPorParticipacion?.GetValueOrDefault(participacion.Id),
                centro, evaluado.Estado switch
                {
                    EstadoAptitudInbound.NoApto => EstadoAptitudInbound.NoApto,
                    _ when consultarFicha => null,
                    EstadoAptitudInbound.EnTolerancia when !puedeValidar => EstadoAptitudInbound.Apto,
                    _ => evaluado.Estado,
                }));
        }

        return filas;
    }
}
