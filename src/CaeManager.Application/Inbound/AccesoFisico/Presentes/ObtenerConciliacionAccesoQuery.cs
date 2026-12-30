using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

/// <summary>IN-22. Conciliación de hoy en Madrid. Incluye las estancias abiertas de días anteriores.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerConciliacionAccesoQuery(Guid CentroId) : IRequest<ConciliacionAccesoDto?>;

public enum EstadoVinculoEntrada { Vigente, ContratoFinalizado, ContratoSuspendido, ContratoFueraDeVigencia, ParticipacionNoAcreditada }

/// <summary>
/// El carné de la entrada puede haber cambiado. Esta lectura no comprueba el QR ni concede acceso. La aptitud es la del Centro: con
/// el vínculo de la entrada vigente, basta con que hoy esté en regla en uno de sus contratos, como en la portería.
/// </summary>
public sealed record EstanciaConciliadaDto(string Trabajador, Guid EmpresaContratistaId, DateTime EntradaUtc,
    VeredictoRegistroAcceso AlEntrar, EstadoVinculoEntrada VinculoActual, bool CredencialDeEntradaEmitida,
    bool AptitudAcreditadaEnElCentro);

public sealed record EntradaNoAutorizadaDto(string Trabajador, Guid EmpresaContratistaId, DateTime EntradaUtc);

/// <summary>Solo entradas registradas, incluso si ya hay salida. No contabiliza intentos ni detecta pasos sin registro.</summary>
public sealed record ConciliacionAccesoDto(DateOnly Dia, IReadOnlyList<EntradaNoAutorizadaDto> EntradasNoAutorizadasDelDia, int Presentes,
    IReadOnlyList<EstanciaConciliadaDto> Incidencias);

public sealed class ObtenerConciliacionAccesoQueryHandler(
    IBitacoraAccesoQueryContext bitacora, IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, IAlcanceDatosService alcance,
    IAutorizacionInbound autorizacion, ISender mediador, IInvalidadorAlcance invalidador,
    ITenantActual tenant, ICurrentUserService usuario) : IRequestHandler<ObtenerConciliacionAccesoQuery, ConciliacionAccesoDto?>
{
    public async Task<ConciliacionAccesoDto?> Handle(ObtenerConciliacionAccesoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var dia = DiaDeNegocio.Hoy();
        var centro = request.CentroId;
        HashSet<Guid>? cartera = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<ConciliacionAccesoDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
                contratos.ContratosAcceso.Where(c => c.CentroId == centro && !c.EstaEliminado), alcance, dentro);
            var ids = visibles.Select(c => c.Id);
            var desde = DiaDeNegocio.InicioEnUtc(dia);
            var hasta = DiaDeNegocio.InicioEnUtc(dia.AddDays(1));
            var denegadas = await bitacora.RegistrosAcceso.MovimientosEfectivos().Where(r => r.CentroId == centro
                    && r.Tipo == TipoRegistroAcceso.Entrada && r.VeredictoAlRegistrar == VeredictoRegistroAcceso.NoAutorizado
                    && r.OcurridoEnUtc >= desde && r.OcurridoEnUtc < hasta && ids.Contains(r.ContratoAccesoId))
                .OrderBy(r => r.OcurridoEnUtc).ThenBy(r => r.Id)
                .Select(r => new EntradaNoAutorizadaDto(r.SujetoNombre, r.EmpresaContratistaId, r.OcurridoEnUtc))
                .ToListAsync(dentro);

            var emitidas = bitacora.EntradasConCredencialEmitida(centro);
            var abiertas = await PresentesAhora.EntradasAbiertas(bitacora, centro)
                .Where(e => ids.Contains(e.ContratoAccesoId))
                .OrderBy(e => e.OcurridoEnUtc).ThenBy(e => e.Id)
                .Select(e => new
                {
                    e.ContratoAccesoId,
                    e.ParticipacionContratoAccesoId,
                    e.EmpresaContratistaId,
                    e.TenantOrigenId,
                    e.TrabajadorOrigenId,
                    e.SujetoNombre,
                    e.OcurridoEnUtc,
                    e.VeredictoAlRegistrar,
                    Emitida = emitidas.Contains(e.Id)
                }).ToListAsync(dentro);
            if (abiertas.Count == 0)
                return new(dia, denegadas, 0, []);

            var contratosDeEntrada = abiertas.Select(e => e.ContratoAccesoId).Distinct().ToList();
            var vinculos = await visibles.AsNoTracking().Include(c => c.Participaciones)
                .Where(c => contratosDeEntrada.Contains(c.Id)).ToDictionaryAsync(c => c.Id, dentro);
            var evaluacion = await new EvaluadorAptitudInbound(contratos, evidencias, plantillas, tipos, alcance)
                .EvaluarAsync(centro, null, dentro, dia: dia);
            var aptos = evaluacion.Trabajadores.Where(t => t.Dto.Estado is EstadoAptitudInbound.Apto or EstadoAptitudInbound.EnTolerancia)
                .Select(t => t.Dto.TrabajadorId).ToHashSet();
            var incidencias = new List<EstanciaConciliadaDto>();
            foreach (var e in abiertas)
            {
                dentro.ThrowIfCancellationRequested();
                var contrato = vinculos[e.ContratoAccesoId];
                var participacion = contrato.ParticipacionVigenteDe(e.TenantOrigenId, dia);
                var estado = contrato.Estado switch
                {
                    EstadoContratoAcceso.Finalizado => EstadoVinculoEntrada.ContratoFinalizado,
                    EstadoContratoAcceso.Suspendido when contrato.FechaCierreReal.HasValue => EstadoVinculoEntrada.ContratoFinalizado,
                    EstadoContratoAcceso.Suspendido => EstadoVinculoEntrada.ContratoSuspendido,
                    _ when contrato.Estado != EstadoContratoAcceso.Activo || !contrato.VigenteEn(dia) => EstadoVinculoEntrada.ContratoFueraDeVigencia,
                    _ when participacion is null || participacion.EmpresaContratistaId != e.EmpresaContratistaId
                        || e.ParticipacionContratoAccesoId != participacion.Id => EstadoVinculoEntrada.ParticipacionNoAcreditada,
                    _ => EstadoVinculoEntrada.Vigente,
                };
                var acredita = estado == EstadoVinculoEntrada.Vigente && aptos.Contains(e.TrabajadorOrigenId)
                    && evaluacion.Identidades.TryGetValue((e.TrabajadorOrigenId, e.ContratoAccesoId), out var identidad)
                    && identidad.TenantOrigenId == e.TenantOrigenId;
                if (!acredita || !e.Emitida || e.VeredictoAlRegistrar == VeredictoRegistroAcceso.NoAutorizado)
                    incidencias.Add(new(e.SujetoNombre, e.EmpresaContratistaId, e.OcurridoEnUtc, e.VeredictoAlRegistrar,
                        estado, e.Emitida, acredita));
            }
            return new(dia, denegadas, abiertas.Count, incidencias);
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || !await Visible(centro, ct)
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.Hoy() != dia)
            return null;
        return resultado;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
