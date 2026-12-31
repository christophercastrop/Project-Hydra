using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;

/// <summary>
/// Una fila del listado: un contrato. El contrato general de un Centro guarda una fila por Empresa contratista y aquí las junta.
/// <paramref name="Principal"/> es la fila que da nombre, fechas y estado al conjunto y la que abre el panel.
/// </summary>
public sealed record ContratoAccesoGrupo(ContratoAccesoFila Principal, IReadOnlyList<ContratoAccesoFila> Filas)
{
    public ContratoAccesoDto Contrato => Principal.Contrato;

    public bool EsGeneral => Contrato.ContratoGeneralId is not null;

    /// <summary>
    /// Las Empresas contratistas que siguen en el contrato, sin repetir y por nombre. Si ya no queda ninguna, las que estuvieron.
    /// </summary>
    public IReadOnlyList<ContratoAccesoFila> Empresas { get; } = EmpresasDe(Filas);

    public int EmpresasSinVincular => Filas.Count(f => f.Contrato.EstaAbierto && !f.Contrato.Vinculado);

    // La fila principal da las fechas comunes. Cada Participación conserva su propio fin.
    internal bool HayVencimientosSinCierre => Filas.Any(f => f.Contrato.EstaAbierto && f.Contrato.VencidoSinCierre);

    /// <summary>En un contrato general, la suma de las de sus Empresas contratistas: cada una tiene su fila.</summary>
    public int AsignacionesPorDecidir => Filas.Sum(f => f.Contrato.AsignacionesPorDecidir ?? 0);

    /// <summary>
    /// El estado del conjunto y, en un contrato general, los de las Empresas contratistas que siguen en él y están en otro: por
    /// todos ellos se encuentra y se cuenta el contrato.
    /// </summary>
    public IReadOnlyList<EstadoContratoAcceso> Estados { get; } =
        [.. Filas.Where(f => f.Contrato.EstaAbierto).Select(f => f.Contrato.Estado).Prepend(Principal.Contrato.Estado).Distinct()];

    public int EmpresasEn(EstadoContratoAcceso estado) => Filas.Count(f => f.Contrato.EstaAbierto && f.Contrato.Estado == estado);

    private static IReadOnlyList<ContratoAccesoFila> EmpresasDe(IReadOnlyList<ContratoAccesoFila> filas)
    {
        var abiertas = filas.Where(f => f.Contrato.EstaAbierto).ToList();
        return (abiertas.Count > 0 ? abiertas : filas)
            .DistinctBy(f => f.Contrato.EmpresaContratistaId)
            .OrderBy(f => f.EmpresaNombre, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}

/// <summary>Los filtros del listado, tal como viajan a la descarga. Vacío es «sin filtro».</summary>
public sealed record FiltroContratosAcceso(string Busqueda = "", string Empresa = "", string Centro = "", string Tipo = "", string? Estado = null)
{
    public bool Activo => !string.IsNullOrWhiteSpace(Busqueda) || Empresa.Length > 0 || Centro.Length > 0 || Tipo.Length > 0
        || !string.IsNullOrWhiteSpace(Estado);
}

/// <summary>Agrupación, filtros, orden y textos de fila que comparten la pantalla y su descarga.</summary>
public static class ListadoContratosAcceso
{
    public static async Task<IReadOnlyList<ContratoAccesoFila>> LeerIndiceAsync(
        IMediator mediator, ResolutorContratosAcceso resolutor, CancellationToken cancellationToken = default)
    {
        var contratos = await mediator.Send(new ObtenerContratosAccesoQuery { SoloIndice = true }, cancellationToken);
        return await resolutor.ResolverAsync(contratos, incluirEmpresasParaBusqueda: true, cancellationToken);
    }

    /// <summary>Conserva el orden en el que aparece la primera fila de cada contrato.</summary>
    public static IReadOnlyList<ContratoAccesoGrupo> Agrupar(IEnumerable<ContratoAccesoFila> filas) =>
        filas.GroupBy(f => f.Contrato.ContratoGeneralId ?? f.Contrato.Id)
            .Select(g => g.ToList())
            .Select(g => new ContratoAccesoGrupo(
                g.OrderBy(f => Peso(f.Contrato.Estado)).ThenBy(f => f.Contrato.FechaInicio)
                    .ThenByDescending(f => f.Contrato.Id == g[0].Contrato.ContratoGeneralId).ThenBy(f => f.Contrato.Id).First(), g))
            .ToList();

    // Un contrato general está Activo mientras lo esté con alguna Empresa contratista.
    private static int Peso(EstadoContratoAcceso estado) => estado switch
    {
        EstadoContratoAcceso.Activo => 0,
        EstadoContratoAcceso.PendienteDeConfirmar => 1,
        EstadoContratoAcceso.Suspendido => 2,
        EstadoContratoAcceso.Finalizado => 3,
        EstadoContratoAcceso.Rechazado => 4,
        _ => 5,
    };

    /// <summary>Todos los filtros menos el de estado: de aquí salen los recuentos de la franja.</summary>
    public static IReadOnlyList<ContratoAccesoGrupo> FiltrarSinEstado(
        IEnumerable<ContratoAccesoGrupo> grupos, FiltroContratosAcceso filtro, IStringLocalizer<TextosContratosAcceso> textos)
    {
        var busqueda = filtro.Busqueda.Trim();
        return grupos.Where(g =>
                (filtro.Empresa.Length == 0 || g.Empresas.Any(f => f.Contrato.EmpresaContratistaId.ToString() == filtro.Empresa))
                && (filtro.Centro.Length == 0 || g.Contrato.CentroId.ToString() == filtro.Centro)
                && (filtro.Tipo.Length == 0 || g.Contrato.Tipo?.ToString() == filtro.Tipo)
                && (busqueda.Length == 0 || Contiene(Nombre(g, textos)) || Contiene(g.Principal.CentroNombre)
                    || g.Filas.Any(f => f.EmpresasParaBusqueda.Any(e => Contiene(e.RazonSocial) || Contiene(e.Cif)))))
            .ToList();

        bool Contiene(string? texto) => texto?.Contains(busqueda, StringComparison.CurrentCultureIgnoreCase) == true;
    }

    public static IReadOnlyList<ContratoAccesoGrupo> FiltrarPorEstadoYOrdenar(IEnumerable<ContratoAccesoGrupo> grupos, string? estado)
    {
        var estados = SeleccionEstados.Separar(estado);
        return grupos.Where(g => estados.Count == 0 || g.Estados.Any(e => estados.Contains(e.ToString())))
            .OrderBy(g => ContratoAccesoUi.RangoDeOrden(g.Contrato.Estado))
            .ThenBy(g => g.Contrato.FinComun ?? DateOnly.MaxValue)
            .ThenBy(g => g.Empresas[0].EmpresaNombre, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>El nombre propio del contrato; sin él, su tipo («Contrato recurrente»).</summary>
    public static string Nombre(ContratoAccesoGrupo grupo, IStringLocalizer<TextosContratosAcceso> textos) =>
        !string.IsNullOrWhiteSpace(grupo.Contrato.Nombre) ? grupo.Contrato.Nombre
        : grupo.Contrato.Tipo is { } tipo
            ? textos["NombrePorTipo", textos[ContratoAccesoUi.ClaveTipo(tipo)].Value.ToLowerInvariant()].Value
            : textos["Kicker"].Value;

    /// <summary>Qué clase de contrato es y en qué Centro.</summary>
    public static string Donde(ContratoAccesoGrupo grupo, IStringLocalizer<TextosContratosAcceso> textos)
    {
        var centro = grupo.Principal.CentroNombre ?? textos["CentroNoDisponible"].Value;
        return grupo.EsGeneral ? $"{textos["ContratoGeneral"].Value} · {centro}"
            : grupo.Contrato.Tipo is { } tipo ? $"{textos[ContratoAccesoUi.ClaveTipo(tipo)].Value} · {centro}"
            : centro;
    }

    public static string EmpresaDe(ContratoAccesoFila fila, IStringLocalizer<TextosContratosAcceso> textos) =>
        fila.EmpresaNombre ?? textos["EmpresaNoDisponible"].Value;

    public static string NombresDe(IEnumerable<ContratoAccesoFila> filas, IStringLocalizer<TextosContratosAcceso> textos) =>
        string.Join(", ", filas.Select(f => EmpresaDe(f, textos)));

    public static IReadOnlyList<string> Limites(ContratoAccesoGrupo grupo, IStringLocalizer<TextosContratosAcceso> textos) =>
        ContratoAccesoUi.TextosLimites(grupo.Contrato, textos);

    /// <summary>Lo que el rótulo del estado no dice. Sin dato en la fila (por qué se suspendió, canceló o rechazó) no hay motivo.</summary>
    public static string? Motivo(ContratoAccesoGrupo grupo, IStringLocalizer<TextosContratosAcceso> textos)
    {
        var contrato = grupo.Contrato;
        List<string> motivos = [];
        // Va el primero: es lo que se puede resolver.
        if (grupo.AsignacionesPorDecidir is > 0 and var porDecidir)
            motivos.Add(textos[porDecidir == 1 ? "UnaAsignacionPorDecidir" : "VariasAsignacionesPorDecidir", porDecidir].Value);
        if (grupo.HayVencimientosSinCierre && (!grupo.EsGeneral || contrato.FinComun < DiaDeNegocio.Hoy()))
        {
            motivos.Add(textos["EstadoMotivoFinSuperado"].Value);
            return string.Join(" · ", motivos);
        }
        if (grupo.HayVencimientosSinCierre)
            motivos.Add(textos["ParticipacionesVencidasSinCierre"].Value);
        if (EnOtroEstado(EstadoContratoAcceso.Suspendido) is > 0 and var suspendidas)
            motivos.Add(textos[suspendidas == 1 ? "GeneralUnaSuspendida" : "GeneralVariasSuspendidas", suspendidas].Value);
        if (EnOtroEstado(EstadoContratoAcceso.PendienteDeConfirmar) is > 0 and var pendientes)
            motivos.Add(textos[pendientes == 1 ? "GeneralUnaPendiente" : "GeneralVariasPendientes", pendientes].Value);
        if (grupo.EmpresasSinVincular is > 0 and var sinVincular)
            motivos.Add(!grupo.EsGeneral ? textos["VincSinVincular"].Value
                : textos[sinVincular == 1 ? "GeneralUnaSinVincular" : "GeneralVariasSinVincular", sinVincular].Value);
        if (motivos.Count > 0)
            return string.Join(" · ", motivos);
        return contrato.Estado == EstadoContratoAcceso.PendienteDeConfirmar ? textos["EstadoMotivoEsperaContratista"].Value : null;

        int EnOtroEstado(EstadoContratoAcceso estado) => estado == contrato.Estado ? 0 : grupo.EmpresasEn(estado);
    }

    /// <summary>El estado del contrato; si sus Empresas contratistas están en estados distintos, el de cada una.</summary>
    public static string EstadoPorEmpresa(ContratoAccesoGrupo grupo, IStringLocalizer<TextosContratosAcceso> textos) =>
        grupo.Estados.Count == 1 ? textos[ContratoAccesoUi.ClaveEstado(grupo.Contrato.Estado)].Value
            : string.Join(", ", grupo.Empresas.Select(f => $"{EmpresaDe(f, textos)}: {textos[ContratoAccesoUi.ClaveEstado(f.Contrato.Estado)].Value}"));

    /// <summary>Lo correcto va sin pastilla: un contrato Activo del que no hay nada pendiente.</summary>
    public static bool EsCorrecto(ContratoAccesoGrupo grupo) =>
        grupo.Contrato.Estado == EstadoContratoAcceso.Activo && !grupo.HayVencimientosSinCierre
        && grupo.EmpresasSinVincular == 0 && grupo.Estados.Count == 1 && grupo.AsignacionesPorDecidir == 0;

    public static TonoBadge Tono(ContratoAccesoGrupo grupo) =>
        grupo.Contrato.Estado == EstadoContratoAcceso.Activo && !EsCorrecto(grupo)
            ? TonoBadge.Advertencia : ContratoAccesoUi.Tono(grupo.Contrato.Estado);
}
