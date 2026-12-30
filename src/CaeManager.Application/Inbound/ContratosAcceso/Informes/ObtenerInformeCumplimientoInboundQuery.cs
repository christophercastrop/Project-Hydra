using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// Cuántos requisitos están al día y cuántos no, de la Empresa contratista y de sus Trabajadores. La unidad es un requisito
/// exigido a un sujeto en una participación vigente del contrato de acceso. Un requisito de Empresa cuenta incluso sin
/// evidencias. Los de Trabajador cuentan desde la asignación confirmada y vigente, incluso antes de la primera evidencia.
/// </summary>
public record RecuentoCumplimientoInbound(
    int RequisitosEmpresaAlDia, int RequisitosEmpresaNoAlDia, int RequisitosTrabajadorAlDia, int RequisitosTrabajadorNoAlDia)
{
    public static RecuentoCumplimientoInbound Cero { get; } = new(0, 0, 0, 0);

    public int TotalAlDia => RequisitosEmpresaAlDia + RequisitosTrabajadorAlDia;

    public int TotalNoAlDia => RequisitosEmpresaNoAlDia + RequisitosTrabajadorNoAlDia;

    internal static RecuentoCumplimientoInbound De(IReadOnlyList<RequisitoDeSujetoInbound> requisitos)
    {
        var deEmpresa = requisitos.Where(r => r.TrabajadorOrigenId is null).Select(r => r.Valorado).ToList();
        var deTrabajadores = requisitos.Where(r => r.TrabajadorOrigenId is not null).Select(r => r.Valorado).ToList();
        return new RecuentoCumplimientoInbound(
            deEmpresa.Count(ValoracionCumplimientoInbound.AlDia), deEmpresa.Count(e => !ValoracionCumplimientoInbound.AlDia(e)),
            deTrabajadores.Count(ValoracionCumplimientoInbound.AlDia), deTrabajadores.Count(e => !ValoracionCumplimientoInbound.AlDia(e)));
    }

    public RecuentoCumplimientoInbound Sumar(RecuentoCumplimientoInbound otro) => new(
        RequisitosEmpresaAlDia + otro.RequisitosEmpresaAlDia, RequisitosEmpresaNoAlDia + otro.RequisitosEmpresaNoAlDia,
        RequisitosTrabajadorAlDia + otro.RequisitosTrabajadorAlDia, RequisitosTrabajadorNoAlDia + otro.RequisitosTrabajadorNoAlDia);
}

/// <summary>El cumplimiento de una Empresa contratista en un Centro o en el conjunto de Centros visibles.</summary>
public record CumplimientoEmpresaContratistaDto(Guid EmpresaContratistaId, string? EmpresaContratista, RecuentoCumplimientoInbound Recuento)
{
    /// <summary>Una vez por Trabajador del Tenant TEC en la Empresa contratista dentro de los Centros de esta fila.</summary>
    public int TrabajadoresConfirmados { get; init; }

    /// <summary>En el total por Empresa contratista, Participaciones del Tenant TCE que entraron en el cálculo,
    /// incluso si no exigían nada. Permite cotejar la cobertura con el listado sin revelar el Tenant TEC.</summary>
    public IReadOnlyList<Guid> ParticipacionesValoradas { get; init; } = [];
}

/// <summary>El cumplimiento de un Centro, por Empresa contratista, con su total.</summary>
public record CumplimientoCentroDto(
    Guid CentroId, string Centro, IReadOnlyList<CumplimientoEmpresaContratistaDto> EmpresasContratistas, RecuentoCumplimientoInbound Total);

/// <summary>El informe de cumplimiento documental, por Centro y por Empresa contratista, con el total general.</summary>
public record InformeCumplimientoInboundDto(IReadOnlyList<CumplimientoCentroDto> Centros, RecuentoCumplimientoInbound Total)
{
    /// <summary>Trabajadores únicos por Empresa contratista entre Centros visibles. Los requisitos cuentan por Participación.</summary>
    public IReadOnlyList<CumplimientoEmpresaContratistaDto> TotalesPorEmpresaContratista { get; init; } = [];

    public static InformeCumplimientoInboundDto Vacio { get; } = new([], RecuentoCumplimientoInbound.Cero);
}

/// <summary>
/// Informe de cumplimiento documental del Tenant TCE del Gestor CAE (IN-53a): por Centro y por Empresa contratista, cuántos
/// requisitos de la Empresa y de sus Trabajadores están al día y cuántos no, con totales. Sin parámetros: lo que lee lo acota
/// el Tenant del contexto y su RLS y la Asignación de Cartera del actor, nunca una coordenada que llegue en la petición.
/// Sin línea Inbound vigente devuelve <c>null</c> porque no se pueden consultar las asignaciones confirmadas.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerInformeCumplimientoInboundQuery : IRequest<InformeCumplimientoInboundDto?>;

/// <summary>
/// <b>Qué es «al día».</b> No hay un segundo criterio: usa <see cref="ValoradorRequisitoInbound"/>, el mismo que «Aptos hoy» y
/// la portería. Cuentan solo los requisitos obligatorios, que son los activos que bloquean el acceso en el contrato con sus
/// valores (plantilla del Centro, exigencias del Cliente empresarial del contrato, nunca las de otro Cliente empresarial del
/// mismo Centro, CA-1, Actividades y riesgos Validados del contrato, y los niveles
/// que añade un «Incluir»; un «Modificar» puede hacer que uno bloquee o deje de bloquear; los de vehículo o máquina no entran);
/// un opcional nunca cuenta como no al día. Se resuelven por capas como en el gate (B-15, <see cref="ResolucionRequisitosPorCapas"/>):
/// un mismo tipo de documento que piden varias capas cuenta una vez con su peor nivel («Cubre N niveles»), una evidencia de un
/// tipo equivalente acredita, en la Empresa contratista <c>SePideA</c> se lee con el país del contrato, y un nivel con «No aplica»
/// vigente no se exige. Un requisito con «No aplica» vigente en todos sus niveles cuenta al día si alguno bloquearía (DECISION_LOG
/// 2026-11-26, «Como cumplido»); el gate tampoco lo exige.
/// Al día es Apto o dentro de su tolerancia (como el gate de acceso); un documento sin veredicto del Gestor CAE o rechazado no
/// está al día. Universo de contratos: el del gate, Activos y vigentes hoy con alguna participación vigente y vinculada con
/// su Tenant TEC (IN-44, parte 2c1), en Centros que no están dados de baja.
///
/// <para>
/// <b>Autorización.</b> Pide <see cref="CapacidadInbound.ValidarInbound"/> (el Gestor CAE: el informe lleva el recuento por
/// requisito de lo que valida) y que el actor opere del lado de gestión; si no, informe vacío sin decir cuál falla. Recorta por
/// Asignación de Cartera como «Aptos hoy»: solo los Centros que el actor ve (<c>ObtenerCentroIdsVisiblesAsync</c>) y solo los
/// contratos de los Clientes empresariales que ve (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>); los «No apto» ajenos
/// solo cuentan de contratos visibles. Además, el Tenant del contexto y su RLS.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Un «No aplica» parcial (solo en algunos niveles de un requisito) no cuenta aparte: el requisito
/// cuenta una vez, con los niveles que siguen exigidos. (2) La cifra de Trabajadores cuenta asignaciones confirmadas, no aptitud.
/// (3) Hereda los huecos del gate: en el Trabajador no se evalúa la máscara de contratación ni <c>SePideA</c>
/// (el Tenant TCE no conoce su modelo de contratación), y los del ajuste «Incluir». Como el gate, no cuenta una Actividad que no vale hoy en el contrato (B15b-5). (4) La unidad es el
/// requisito por sujeto y participación: dos contratos de la misma Empresa contratista en un Centro cuentan dos veces el
/// mismo requisito. Dentro de una participación, un mismo tipo de documento exigido por varias plantillas cuenta
/// una vez, con el peor nivel, como el gate. (5) <c>SePideA</c> en los requisitos
/// de la Empresa contratista se lee con <c>ContratoAcceso.PaisEmpresaContratista</c>: el país es el del contrato, no el de cada
/// Empresa contratista participante (hueco 10 de «Aptos hoy»). Hoy no es reproducible, porque solo se copia el vínculo de
/// <c>ContratoAcceso.EmpresaContratistaId</c>; hay que resolverlo antes de abrir la segunda vinculación.
/// </para>
/// </summary>
public class ObtenerInformeCumplimientoInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario,
    ISender mediador, IInvalidadorAlcance invalidador)
    : IRequestHandler<ObtenerInformeCumplimientoInboundQuery, InformeCumplimientoInboundDto?>
{
    public async Task<InformeCumplimientoInboundDto?> Handle(
        ObtenerInformeCumplimientoInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return InformeCumplimientoInboundDto.Vacio;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return InformeCumplimientoInboundDto.Vacio;
        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return null;

        var usuarioInicial = await usuario.ObtenerUsuarioActualIdAsync();
        var hoy = DiaDeNegocio.Hoy();
        var centroIds = await ValoracionCumplimientoInbound.CentrosDelInformeAsync(contratosContext, alcanceDatos, hoy, cancellationToken);
        var datos = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroIds, hoy,
            cancellationToken, incluirAsignadosSinEvidencia: true);

        var personasPorEmpresa = new Dictionary<Guid, HashSet<(Guid TenantTec, Guid Trabajador)>>();
        var participacionesPorEmpresa = new Dictionary<Guid, List<Guid>>();
        var porCentro = new List<(Guid CentroId, Dictionary<Guid, RecuentoCumplimientoInbound> PorEmpresa, Dictionary<Guid, int> Personas)>();
        foreach (var centro in datos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var porEmpresa = RecontarCentro(centro, hoy, personasPorEmpresa, participacionesPorEmpresa, out var personas);
            // Un Centro sin ningún contrato visible para el actor no aparece (ni su nombre).
            if (porEmpresa.Count > 0)
                porCentro.Add((centro.CentroId, porEmpresa, personas));
        }

        if (porCentro.Count == 0)
            return InformeCumplimientoInboundDto.Vacio;

        var empresaIds = porCentro.SelectMany(c => c.PorEmpresa.Keys).Distinct().ToList();
        var presentables = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresasContext.Empresas, alcanceDatos, usuario, cancellationToken);
        var empresas = await presentables
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);
        var nombresCentro = await centrosContext.Centros
            .Where(c => centroIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Nombre })
            .ToDictionaryAsync(c => c.Id, c => c.Nombre, cancellationToken);

        var centros = porCentro
            .Select(c =>
            {
                var filas = c.PorEmpresa
                    .Select(p => new CumplimientoEmpresaContratistaDto(p.Key, empresas.GetValueOrDefault(p.Key), p.Value)
                    {
                        TrabajadoresConfirmados = c.Personas[p.Key]
                    })
                    .OrderBy(f => f.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.EmpresaContratistaId)
                    .ToList();
                return new CumplimientoCentroDto(
                    c.CentroId, nombresCentro.GetValueOrDefault(c.CentroId) ?? string.Empty, filas,
                    filas.Aggregate(RecuentoCumplimientoInbound.Cero, (suma, f) => suma.Sumar(f.Recuento)));
            })
            .OrderBy(c => c.Centro, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.CentroId)
            .ToList();
        var totalesPorEmpresa = centros.SelectMany(c => c.EmpresasContratistas)
            .GroupBy(f => f.EmpresaContratistaId)
            .Select(g => new CumplimientoEmpresaContratistaDto(g.Key, empresas.GetValueOrDefault(g.Key),
                g.Aggregate(RecuentoCumplimientoInbound.Cero, (suma, f) => suma.Sumar(f.Recuento)))
            {
                TrabajadoresConfirmados = personasPorEmpresa[g.Key].Count,
                ParticipacionesValoradas = participacionesPorEmpresa[g.Key]
            })
            .OrderBy(f => f.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.EmpresaContratistaId)
            .ToList();
        // Durante la valoración pueden cambiar la cartera o el Producto Contratado.
        invalidador.Invalidar();
        if (DiaDeNegocio.Hoy() != hoy || await usuario.ObtenerUsuarioActualIdAsync() != usuarioInicial
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return InformeCumplimientoInboundDto.Vacio;
        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return null;
        var permitidos = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (permitidos is not null && centros.Any(c => !permitidos.Contains(c.CentroId)))
            return InformeCumplimientoInboundDto.Vacio;
        var ids = datos.SelectMany(c => c.Contratos).Select(c => c.Id).Distinct().ToArray();
        var vigentes = contratosContext.CentrosVigentes;
        var actuales = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.Where(c => ids.Contains(c.Id) && vigentes.Contains(c.CentroId)), alcanceDatos, cancellationToken);
        if (await actuales.CountAsync(cancellationToken) != ids.Length)
            return InformeCumplimientoInboundDto.Vacio;
        var nombres = empresas.Keys.ToArray();
        var aunPresentables = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresasContext.Empresas, alcanceDatos, usuario, cancellationToken);
        if (nombres.Length > 0 && await aunPresentables.CountAsync(e => nombres.Contains(e.Id), cancellationToken) != nombres.Length)
            return InformeCumplimientoInboundDto.Vacio;
        return new InformeCumplimientoInboundDto(
            centros, centros.Aggregate(RecuentoCumplimientoInbound.Cero, (suma, c) => suma.Sumar(c.Total)))
        {
            TotalesPorEmpresaContratista = totalesPorEmpresa
        };
    }

    /// <summary>
    /// El recuento por Empresa contratista de los contratos que cuentan en el Centro y que el actor ve. Qué es al día lo decide el
    /// valorador (<see cref="ValoracionCumplimientoInbound.AlDia"/>); aquí solo se cuenta.
    /// </summary>
    private static Dictionary<Guid, RecuentoCumplimientoInbound> RecontarCentro(
        ValoracionCumplimientoInbound.DatosCentro centro, DateOnly hoy,
        Dictionary<Guid, HashSet<(Guid TenantTec, Guid Trabajador)>> personasPorEmpresa,
        Dictionary<Guid, List<Guid>> participacionesPorEmpresa, out Dictionary<Guid, int> personas)
    {
        var participaciones = ValoracionCumplimientoInbound.ValorarPorParticipacion(centro, hoy);
        var porEmpresa = new Dictionary<Guid, RecuentoCumplimientoInbound>();
        var porPersona = new Dictionary<Guid, HashSet<(Guid TenantTec, Guid Trabajador)>>();
        foreach (var (contrato, participacion, requisitos) in participaciones)
        {
            var empresaContratistaId = participacion.EmpresaContratistaId;
            if (!participacionesPorEmpresa.TryGetValue(empresaContratistaId, out var valoradas))
                participacionesPorEmpresa[empresaContratistaId] = valoradas = [];
            valoradas.Add(participacion.Id);
            if (!porPersona.TryGetValue(empresaContratistaId, out var unicos))
                porPersona[empresaContratistaId] = unicos = [];
            var tec = participacion.TenantContratistaId!.Value;
            foreach (var trabajador in centro.AsignadosDelInforme![(tec, contrato)])
                unicos.Add((tec, trabajador));
            var recuento = RecuentoCumplimientoInbound.De(requisitos);
            porEmpresa[empresaContratistaId] =
                porEmpresa.TryGetValue(empresaContratistaId, out var previo) ? previo.Sumar(recuento) : recuento;
        }

        foreach (var (empresa, trabajadores) in porPersona)
        {
            if (personasPorEmpresa.TryGetValue(empresa, out var acumulados))
                acumulados.UnionWith(trabajadores);
            else
                personasPorEmpresa.Add(empresa, trabajadores);
        }
        personas = porPersona.ToDictionary(p => p.Key, p => p.Value.Count);
        return porEmpresa;
    }
}
