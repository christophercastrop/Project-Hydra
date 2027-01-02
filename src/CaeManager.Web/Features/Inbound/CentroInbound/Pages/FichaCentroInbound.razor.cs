using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Inbound.CentroInbound.Pages;

/// <summary>
/// Centro de Inbound (tarjeta 14), vista del Gestor CAE del Tenant TCE. Lee la ficha con <see cref="ObtenerCentroInboundPorIdQuery"/> (que
/// devuelve null si el Centro no es visible) y los contratos de acceso del Centro con <see cref="ObtenerContratosAccesoQuery"/>; Aptos
/// hoy (<c>ObtenerAptosHoyDelCentroQuery</c>) e Información del Centro van por sus puertos. La autoridad es la de las Queries; la
/// pantalla no cambia datos. La lista de evacuación la genera <see cref="ObtenerListaEvacuacionDelCentroQuery"/>, que deja constancia
/// de la descarga y devuelve null cuando no la entrega, sin decir por qué.
/// </summary>
public partial class FichaCentroInbound : IAsyncDisposable
{
    private const string PestanaAptos = "Aptos";
    private const string PestanaRequisitos = "Requisitos";
    private const string PestanaEmpresas = "Empresas";
    private const string PestanaInformacion = "Informacion";
    private const string SinDato = "—";
    private string SinDatoTitulo => Textos["TodaviaNoDisponible"].Value;

    [Parameter] public Guid CentroId { get; set; }

    /// <summary>
    /// Trabajador que hay que localizar en «Aptos hoy» (?trabajador=, desde el buscador global). No concede nada: si no está entre
    /// las filas que devuelve la lectura del Centro, la pantalla es la de siempre y no lo menciona.
    /// </summary>
    [SupplyParameterFromQuery(Name = "trabajador")] public string? TrabajadorBuscado { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private IAptosHoyDelCentro AptosHoy { get; set; } = default!;
    [Inject] private IInformacionDelCentro InformacionCentro { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<FichaCentroInbound> Registro { get; set; } = default!;

    private ElementReference _raiz;
    private IJSObjectReference? _modulo;
    private bool _descargando;
    private string? _errorDescarga;
    private bool _desechado;

    private CentroInboundDetalleDto? _centro;
    private IReadOnlyList<ContratoAccesoFila> _contratos = [];
    private IReadOnlyList<TrabajadorAptoHoy>? _aptos;
    private IReadOnlyDictionary<Guid, int> _aptosPorContrato = new Dictionary<Guid, int>();
    private IReadOnlyDictionary<Guid, int>? _asignados;
    private QueSeLePediraInboundDto? _requisitos;
    private IReadOnlyList<DocumentoInformacionCentro>? _informacion;
    private IReadOnlyList<PestanaDefinicion> _pestanas = [];
    private IReadOnlyList<OpcionFranjaEstado> _opcionesAptitud = [];

    /// <summary>
    /// Falso si alguna fila llega con la proyección restringida (sin <c>ValidarInbound</c>, duda 6): la pantalla no pinta
    /// requisito, tipo de contrato ni el estado «en tolerancia».
    /// </summary>
    private bool ProyeccionCompleta => _aptos is null || _aptos.All(a => a.ConRequisito);
    private string _pestanaActiva = PestanaAptos;
    private DateOnly _hoy = DiaDeNegocio.Hoy();
    private bool _cargando = true;
    private bool _noEncontrado;
    private bool _errorCarga;
    private Guid _idCargado;
    private Guid? _trabajadorLocalizado;
    private bool _hayCarga;

    private string _busquedaAptos = string.Empty;
    private string _empresaAptos = string.Empty;
    private string? _estadoAptos;

    private IReadOnlyList<BreadcrumbElemento> Miguero =>
        [new BreadcrumbElemento(Textos["Centros"].Value), new BreadcrumbElemento(_centro?.Nombre ?? "…")];

    protected override async Task OnParametersSetAsync()
    {
        Guid? trabajador = Guid.TryParse(TrabajadorBuscado, out var id) ? id : null;
        var otroTrabajador = trabajador is not null && trabajador != _trabajadorLocalizado;
        _trabajadorLocalizado = trabajador;
        if (otroTrabajador || (trabajador is not null && _idCargado != CentroId))
            MostrarAptosSinFiltros();

        // Con otro Trabajador se vuelve a leer también el mismo Centro: la lectura es la que comprueba el acceso.
        if (_hayCarga && _idCargado == CentroId && !otroTrabajador)
            return;
        _hayCarga = true;
        _idCargado = CentroId;
        await CargarAsync();
    }

    // Que ni la pestaña ni un filtro anterior escondan al Trabajador buscado.
    private void MostrarAptosSinFiltros()
    {
        _pestanaActiva = PestanaAptos;
        _busquedaAptos = _empresaAptos = string.Empty;
        _estadoAptos = null;
    }

    private string _direccion = string.Empty;

    protected override void OnInitialized()
    {
        _direccion = Navegacion.Uri;
        Navegacion.LocationChanged += AlNavegar;
    }

    // Volver a elegir en el buscador al mismo Trabajador navega a la misma dirección: los parámetros no cambian y Blazor no
    // avisa a la página. Se le vuelve a mostrar y se vuelve a leer, que es lo que comprueba el acceso.
    private void AlNavegar(object? sender, LocationChangedEventArgs e)
    {
        var repetida = e.Location == _direccion;
        _direccion = e.Location;
        if (!repetida || _trabajadorLocalizado is null)
            return;

        _ = InvokeAsync(async () =>
        {
            MostrarAptosSinFiltros();
            var carga = CargarAsync();
            StateHasChanged();
            await carga;
            StateHasChanged();
        });
    }

    public async ValueTask DisposeAsync()
    {
        _desechado = true;
        Navegacion.LocationChanged -= AlNavegar;
        if (_modulo is not null)
        {
            try
            {
                await _modulo.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // El circuito ya no está: no queda nada que soltar en el navegador.
            }
        }
    }

    // Se entrega en dos pasos: el navegador recibe el fichero sin guardarlo y solo se le pide guardar si la ficha sigue siendo
    // la misma. Se comprueba tras cada espera, para no entregar la lista de un Centro que ya no está en pantalla.
    private async Task DescargarEvacuacionAsync()
    {
        if (_descargando)
            return;

        _descargando = true;
        _errorDescarga = null;
        var carga = _carga;
        var centroId = CentroId;
        bool Vigente() => !_desechado && carga == _carga;
        try
        {
            var lista = await Mediator.Send(new ObtenerListaEvacuacionDelCentroQuery(centroId));
            if (!Vigente())
                return;
            if (lista is null)
            {
                _errorDescarga = Textos["EvacuacionNoDescargada"].Value;
                return;
            }

            if (_modulo is null)
            {
                var modulo = await JS.InvokeAsync<IJSObjectReference>("import", "./js/descarga-pdf-unido.js");
                // La ficha pudo cerrarse, o la descarga de otro Centro importarlo antes: esta referencia no la soltaría nadie.
                if (_desechado || _modulo is not null)
                    await modulo.DisposeAsync();
                if (_desechado)
                    return;
                _modulo ??= modulo;
            }
            using var referencia = new DotNetStreamReference(new MemoryStream(lista.Contenido, writable: false));
            await using var preparado = await _modulo.InvokeAsync<IJSObjectReference>("prepararFichero", referencia, lista.TipoMime);
            if (!Vigente())
                return;
            await preparado.InvokeVoidAsync("descargar", lista.NombreArchivo, _raiz);
        }
        catch (Exception excepcion)
        {
            Registro.LogWarning("No se ha podido descargar la lista de evacuación del Centro {CentroId}. {Diagnostico}",
                centroId, DiagnosticoExcepcion.Describir(excepcion));
            if (Vigente())
                _errorDescarga = Textos["EvacuacionNoDescargada"].Value;
        }
        finally
        {
            // La descarga de una carga anterior no toca el botón de la que hay en pantalla.
            if (carga == _carga)
                _descargando = false;
        }
    }

    // Cada carga cuenta una generación y lee para el CentroId con el que empezó: si CentroId cambia con una carga en curso,
    // la anterior no pinta nada al terminar, así que la ficha nunca mezcla la cabecera de un Centro con los contratos, los
    // aptos o la Información del Centro de otro (Codex, ronda 1 de la PR 3 de B-29).
    private int _carga;

    private async Task CargarAsync()
    {
        var carga = ++_carga;
        var centroId = CentroId;
        _cargando = true;
        _errorCarga = false;
        _noEncontrado = false;
        _errorDescarga = null;
        _descargando = false;
        try
        {
            var hoy = DiaDeNegocio.Hoy();
            var centro = await Mediator.Send(new ObtenerCentroInboundPorIdQuery(centroId));
            if (carga != _carga)
                return;
            if (centro is null)
            {
                _centro = null;
                _noEncontrado = true;
                return;
            }

            var resueltos = await Resolutor.ResolverConParticipantesAsync(await Mediator.Send(new ObtenerContratosAccesoQuery(centroId)));
            var contratos = resueltos
                .OrderBy(f => f.Contrato.Estado is Domain.Inbound.ContratosAcceso.EstadoContratoAcceso.Rechazado
                    or Domain.Inbound.ContratosAcceso.EstadoContratoAcceso.Cancelado ? 1 : 0)
                .ThenBy(f => f.Contrato.FechaFin ?? DateOnly.MaxValue)
                .ThenBy(f => f.EmpresaNombre, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            var aptos = await AptosHoy.ObtenerAsync(centroId, contratosResueltos: resueltos);
            var informacion = await InformacionCentro.ListarAsync(centroId);
            if (carga != _carga)
                return;
            var requisitos = await RequisitosDelCentroAsync(centroId);
            if (carga != _carga)
                return;

            var asignados = await AsignadosAsync(contratos);
            if (carga != _carga)
                return;

            _hoy = hoy;
            _asignados = asignados;
            _centro = centro;
            _contratos = contratos;
            _aptos = aptos;
            _aptosPorContrato = ContarAptos(contratos, aptos, hoy);
            _requisitos = requisitos;
            _informacion = informacion;
            // La proyección restringida ya trae «en tolerancia» como apto (duda 6): no se ofrece un estado que no puede salir.
            _opcionesAptitud =
            [
                new OpcionFranjaEstado(Textos["Aptos"].Value, TonoBadge.Exito, nameof(EstadoAptitudHoy.Apto)),
                .. ProyeccionCompleta
                    ? new[] { new OpcionFranjaEstado(Textos["EnTolerancia"].Value, TonoBadge.Tolerancia, nameof(EstadoAptitudHoy.EnTolerancia)) }
                    : Array.Empty<OpcionFranjaEstado>(),
                new OpcionFranjaEstado(Textos["NoAptos"].Value, TonoBadge.Peligro, nameof(EstadoAptitudHoy.NoApto)),
            ];
            // El contador dice lo mismo que la tarjeta «Aptos hoy»; los No aptos ya están en ella y en el filtro.
            var aptosHoy = _aptos is null ? (int?)null : ContarAptosHoy(_aptos);
            var numeroContratos = ListadoContratosAcceso.Agrupar(_contratos).Count;
            _pestanas =
            [
                new PestanaDefinicion(PestanaAptos, Textos["AptosHoy"].Value)
                {
                    Contador = aptosHoy is int cantidad ? new ContadorPestana(cantidad, GlosaAptos(cantidad)) : null,
                },
                new PestanaDefinicion(PestanaRequisitos, Textos["RequisitosCentro"].Value),
                new PestanaDefinicion(PestanaEmpresas, Textos["EmpresasContratistas"].Value)
                {
                    Contador = new ContadorPestana(numeroContratos, Textos[numeroContratos == 1 ? "ContadorContrato" : "ContadorContratos"].Value),
                },
                new PestanaDefinicion(PestanaInformacion, Textos["InformacionCentro"].Value)
                {
                    Contador = _informacion is null ? null : new ContadorPestana(_informacion.Count, GlosaDocumentos(_informacion.Count)),
                },
            ];
        }
        catch (Exception)
        {
            if (carga == _carga)
                _errorCarga = true;
        }
        finally
        {
            if (carga == _carga)
                _cargando = false;
        }
    }

    private async Task<IReadOnlyDictionary<Guid, int>?> AsignadosAsync(IReadOnlyList<ContratoAccesoFila> contratos)
    {
        try
        {
            return await Mediator.Send(new ObtenerActividadContratosAccesoQuery(contratos.Select(f => f.Contrato.Id).ToList()));
        }
        catch (Exception)
        {
            // Sin esta lectura la columna queda sin dato; el resto de la ficha sigue disponible.
            return null;
        }
    }

    // Sin contrato concreto se resuelven las capas del Centro y del Cliente empresarial. La consulta
    // fusiona los niveles por sujeto y tipo documental y aplica el criterio conservador sin país conocido.
    private async Task<QueSeLePediraInboundDto?> RequisitosDelCentroAsync(Guid centroId)
    {
        try
        {
            var resultado = await Mediator.Send(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(centroId));
            return resultado.EsExitoso ? resultado.Valor : null;
        }
        catch (Exception)
        {
            // Una lectura fallida deja el indicador sin dato y mantiene accesibles las demás pestañas.
            return null;
        }
    }

    private static Dictionary<Guid, int> ContarAptos(
        IReadOnlyList<ContratoAccesoFila> contratos, IReadOnlyList<TrabajadorAptoHoy>? aptos, DateOnly hoy)
    {
        if (aptos is null)
            return [];

        // La consulta ya consolida al Trabajador con su estado en el Centro. Solo se puede atribuir
        // el total de su Empresa contratista a una fila si hay un único contrato vigente para ella.
        var porEmpresa = aptos.SelectMany(a => a.EmpresasContratistaIds.Select(id => (EmpresaId: id, a.Estado)))
            .GroupBy(a => a.EmpresaId)
            .ToDictionary(g => g.Key, g => g.Count(a => a.Estado != EstadoAptitudHoy.NoApto));
        // EmpresaContratistaId identifica a la Empresa de alta incluso tras su retirada. Comprobar la
        // participación de hoy antes de poner un número junto a ese nombre (ParticipacionContratoAcceso.VigenteEn).
        var porEmpresaVigente = contratos.Select(f => f.Contrato).Where(c => c.VigenteHoy)
            .SelectMany(c => c.Participaciones
                .Where(p => p.FechaAlta <= hoy && (p.Estado == EstadoParticipacionContrato.Activa
                    || (p.Estado == EstadoParticipacionContrato.Retirada && hoy < p.FechaRetirada)))
                .Select(p => (p.EmpresaContratistaId, Contrato: c)))
            .GroupBy(par => par.EmpresaContratistaId);

        // El criterio de vigencia es el del contrato (incluye un Finalizado dentro de su periodo), más ancho que el de la aptitud,
        // y dos contratos vigentes de la misma Empresa dejan «sin dato». Una Empresa sin ningún Trabajador con evidencia tampoco
        // tiene número (la consulta de aptos solo lista Trabajadores con evidencia), y cada Trabajador cuenta con su estado
        // en el Centro, también para las demás Empresas por las que se le encuentra: puede entrar por el contrato de otra.
        // shortcut: sin denominador de asignados, añadirlo cuando B-17 dé el cupo ocupado por contrato
        return porEmpresaVigente.Where(g => g.Count() == 1 && porEmpresa.ContainsKey(g.Key))
            .Select(g => g.Single())
            .Where(par => par.Contrato.Vinculado && par.Contrato.EmpresaContratistaId == par.EmpresaContratistaId)
            .Select(par => par.Contrato)
            .ToDictionary(c => c.Id, c => porEmpresa[c.EmpresaContratistaId]);
    }

    private static int ContarPorEstado(IReadOnlyList<TrabajadorAptoHoy> aptos, EstadoAptitudHoy estado) =>
        aptos.Count(a => a.Estado == estado);

    // Aptos hoy son todos menos los No aptos: en la proyección completa incluye a quien está en tolerancia.
    private static int ContarAptosHoy(IReadOnlyList<TrabajadorAptoHoy> aptos) =>
        aptos.Count - ContarPorEstado(aptos, EstadoAptitudHoy.NoApto);

    private string GlosaAptos(int cantidad) => Textos[cantidad == 1 ? "ContadorApto" : "ContadorAptos"].Value;

    private string GlosaNoAptos(int cantidad) => Textos[cantidad == 1 ? "ContadorNoApto" : "ContadorNoAptos"].Value;

    private string GlosaDocumentos(int cantidad) => Textos[cantidad == 1 ? "ContadorDocumento" : "ContadorDocumentos"].Value;

    private int EmpresasConContratoActivo => _contratos
        .Where(c => c.Contrato.Estado == EstadoContratoAcceso.Activo)
        .SelectMany(c => c.Contrato.Participaciones.Where(p => p.Estado == CaeManager.Domain.Inbound.ContratosAcceso.EstadoParticipacionContrato.Activa))
        .Select(p => p.EmpresaContratistaId).Distinct().Count();

    // Las Empresas que participan hoy en el contrato; sin ninguna (contrato cerrado), la del alta.
    private string EmpresasDelContrato(ContratoAccesoFila fila)
    {
        var noDisponible = TextosContrato["EmpresaNoDisponible"].Value;
        var nombres = fila.Contrato.Participaciones
            .Where(p => p.Estado == CaeManager.Domain.Inbound.ContratosAcceso.EstadoParticipacionContrato.Activa)
            .Select(p => (p.EmpresaContratistaId == fila.Contrato.EmpresaContratistaId
                ? fila.EmpresaNombre : fila.NombresPorParticipacion?.GetValueOrDefault(p.Id)) ?? noDisponible)
            .Distinct().ToList();
        return nombres.Count == 0 ? fila.EmpresaNombre ?? noDisponible : string.Join(" · ", nombres);
    }

    private string ResumenContratos => Textos["ResumenContratos",
        _contratos.Count(c => c.Contrato.Estado == EstadoContratoAcceso.PendienteDeConfirmar),
        _contratos.Count(c => c.Contrato.Estado == EstadoContratoAcceso.Rechazado)].Value;

    private static int ContarPendientes(IReadOnlyList<DocumentoInformacionCentro> informacion) =>
        informacion.Count(d => d.Pendiente);

    private void CambiarPestana(string id) => _pestanaActiva = id;

    private void IrABreadcrumb(int indice)
    {
        if (indice == 0)
            Navegacion.NavigateTo("/inbound/centros");
    }

    // ---------------------------------------------------------------- Aptos hoy

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busquedaAptos)
        || _empresaAptos.Length != 0 || !string.IsNullOrEmpty(_estadoAptos);

    private IEnumerable<TrabajadorAptoHoy> SinEstado =>
        (_aptos ?? [])
        .Where(a => string.IsNullOrWhiteSpace(_busquedaAptos)
            || a.Nombre.Contains(_busquedaAptos.Trim(), StringComparison.CurrentCultureIgnoreCase)
            || a.DniParcial.Contains(_busquedaAptos.Trim(), StringComparison.CurrentCultureIgnoreCase))
        .Where(a => _empresaAptos.Length == 0 || a.EmpresasParaFiltrar.Contains(_empresaAptos));

    // Primero el Trabajador que se buscó y después lo que no deja entrar, lo que vence y al final los aptos (maqueta).
    private IReadOnlyList<TrabajadorAptoHoy> AptosVisibles =>
        SinEstado
            .Where(a => string.IsNullOrEmpty(_estadoAptos) || SeleccionEstados.Separar(_estadoAptos).Contains(a.Estado.ToString()))
            .OrderByDescending(a => a.TrabajadorId == _trabajadorLocalizado)
            .ThenByDescending(a => a.Estado)
            .ThenBy(a => a.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.Nombre, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private IReadOnlyDictionary<string, int> RecuentosAptos =>
        SinEstado.GroupBy(a => a.Estado.ToString()).ToDictionary(g => g.Key, g => g.Count());

    private IReadOnlyList<OpcionEstado> OpcionesEmpresaAptos =>
        (_aptos ?? []).SelectMany(a => a.EmpresasParaFiltrar).Distinct().OrderBy(e => e, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new OpcionEstado(e, e)).ToList();

    private Task BuscarAptos(string texto)
    {
        _busquedaAptos = texto ?? string.Empty;
        return Task.CompletedTask;
    }

    private void CambiarEmpresaAptos(string valor) => _empresaAptos = valor;

    private void CambiarEstadoAptos(string? valor) => _estadoAptos = valor;

    private static TonoBadge TonoDe(EstadoAptitudHoy estado) => estado switch
    {
        EstadoAptitudHoy.Apto => TonoBadge.Exito,
        EstadoAptitudHoy.EnTolerancia => TonoBadge.Tolerancia,
        _ => TonoBadge.Peligro,
    };

    private string TextoDe(EstadoAptitudHoy estado) => estado switch
    {
        EstadoAptitudHoy.Apto => Textos["Apto"].Value,
        EstadoAptitudHoy.EnTolerancia => Textos["VencidoEnTolerancia"].Value,
        _ => Textos["NoApto"].Value,
    };
}
