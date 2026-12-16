using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPrevisionAccesoInboundQuery(Guid CentroId, int Dias) : IRequest<PrevisionAccesoInboundDto?>;

/// <summary>Primera pérdida dentro del periodo. Cada Trabajador se cuenta una sola vez en cada ámbito.</summary>
public sealed record PerdidaAccesoInboundDto(DateOnly Dia, int SinVinculoVigente, int PorRequisitos);

public sealed record PrevisionEmpresaInboundDto(Guid EmpresaContratistaId, int ConAptitudHoy,
    IReadOnlyList<PerdidaAccesoInboundDto> PrimerasPerdidas);

/// <summary>
/// IN-19. Aptitud documental de la cartera actual si no hay nuevas aportaciones. No anticipa vencimientos
/// de salud ni autoriza entradas. Una misma persona puede contar para varias Empresas, pero solo una vez en el Centro.
/// </summary>
public sealed record PrevisionAccesoInboundDto(Guid CentroId, DateOnly Desde, DateOnly Hasta, bool HayAltasProgramadasSinValorar, int ConAptitudHoy,
    IReadOnlyList<PerdidaAccesoInboundDto> PrimerasPerdidas, IReadOnlyList<PrevisionEmpresaInboundDto> Empresas);

public sealed class ObtenerPrevisionAccesoInboundQueryHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, IAlcanceDatosService alcance,
    IAutorizacionInbound autorizacion, ISender mediador, IInvalidadorAlcance invalidador)
    : IRequestHandler<ObtenerPrevisionAccesoInboundQuery, PrevisionAccesoInboundDto?>
{
    public async Task<PrevisionAccesoInboundDto?> Handle(ObtenerPrevisionAccesoInboundQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || request.Dias is < 1 or > 366 || request.CentroId == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var hoy = DiaDeNegocio.Hoy();
        var hasta = hoy.AddDays(request.Dias);
        var altasProgramadas = false;
        var evaluar = await contratos.EnInstantaneaDeLecturaAsync<Func<DateOnly, EvaluacionAptitudCentro>?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await alcance.OperaDesdeElLadoDeGestionAsync(dentro)
                || !await alcance.CentroVisibleAsync(request.CentroId, dentro)
                || !await contratos.CentrosVigentes.AnyAsync(id => id == request.CentroId, dentro))
                return null;

            // Las asignaciones confirmadas se consultan con vigencia de hoy. No presumir que un contrato
            // futuro dará continuidad al acceso de una persona concreta.
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
                contratos.ContratosAcceso.AsNoTracking().Where(c => c.CentroId == request.CentroId
                    && c.Estado == EstadoContratoAcceso.Activo && c.FechaInicio <= hasta
                    && (c.FechaFin == null || c.FechaFin > hoy)), alcance, dentro);
            altasProgramadas = await visibles.AnyAsync(c => c.FechaInicio > hoy
                || c.Participaciones.Any(p => p.Estado == EstadoParticipacionContrato.Activa
                    && p.FechaAlta > hoy && p.FechaAlta <= hasta && (c.FechaFin == null || p.FechaAlta <= c.FechaFin)), dentro);
            return await new EvaluadorAptitudInbound(contratos, evidencias, plantillas, tipos, alcance)
                .PrepararPrevisionAsync(request.CentroId, hoy, dentro);
        }, ct);
        if (evaluar is null)
            return null;

        var centro = new Serie();
        var empresas = new Dictionary<Guid, Serie>();
        foreach (var fila in evaluar(hoy).Trabajadores.Where(t => t.Dto.Estado != EstadoAptitudInbound.NoApto))
        {
            centro.Incluir(fila.Dto.TrabajadorId);
            foreach (var empresa in fila.Dto.EmpresasContratistaIds!)
            {
                if (!empresas.TryGetValue(empresa, out var serie))
                    empresas.Add(empresa, serie = new Serie());
                serie.Incluir(fila.Dto.TrabajadorId);
            }
        }

        // La foto se ha leído en una sola transacción. No mantenerla abierta durante la proyección.
        for (var i = 1; i <= request.Dias && centro.Quedan; i++)
        {
            ct.ThrowIfCancellationRequested();
            var dia = hoy.AddDays(i);
            var filas = evaluar(dia).Trabajadores.ToDictionary(t => t.Dto.TrabajadorId, t => t.Dto);
            centro.Comparar(dia, filas, null);
            foreach (var (empresa, serie) in empresas)
                serie.Comparar(dia, filas, empresa);
        }
        return new(request.CentroId, hoy, hasta, altasProgramadas, centro.Inicial, centro.Perdidas,
            empresas.OrderBy(p => p.Key).Select(p => new PrevisionEmpresaInboundDto(
                p.Key, p.Value.Inicial, p.Value.Perdidas)).ToArray());
    }

    private sealed class Serie
    {
        private readonly HashSet<Guid> _restantes = [];
        public int Inicial { get; private set; }
        public bool Quedan => _restantes.Count != 0;
        public List<PerdidaAccesoInboundDto> Perdidas { get; } = [];

        public void Incluir(Guid id)
        {
            if (_restantes.Add(id))
                Inicial++;
        }

        public void Comparar(DateOnly dia, Dictionary<Guid, AptoHoyDto> filas, Guid? empresa)
        {
            var sinVinculo = 0;
            var bloqueados = 0;
            _restantes.RemoveWhere(id =>
            {
                if (!filas.TryGetValue(id, out var fila)
                    || empresa.HasValue && !fila.EmpresasContratistaIds!.Contains(empresa.Value))
                    sinVinculo++;
                else if (fila.Estado == EstadoAptitudInbound.NoApto)
                    bloqueados++;
                else
                    return false;
                return true;
            });
            if (sinVinculo + bloqueados > 0)
                Perdidas.Add(new(dia, sinVinculo, bloqueados));
        }
    }
}
