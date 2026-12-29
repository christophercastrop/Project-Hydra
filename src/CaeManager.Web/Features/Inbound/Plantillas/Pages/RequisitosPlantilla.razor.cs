using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Services;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.Plantillas.Pages;

/// <summary>
/// Requisitos de una plantilla y su edición (tarjeta 9 de Inbound). Una sola lectura (<see cref="ObtenerPlantillaRequisitosPorIdQuery"/>)
/// con la <c>Version</c> que cada comando devuelve tal cual: ante un conflicto se vuelve a leer la plantilla.
/// </summary>
public partial class RequisitosPlantilla
{
    [Parameter] public Guid Id { get; set; }
    [CascadingParameter] private Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary><c>?anadir=true</c> abre el panel para añadir un requisito (enlace de «Añadir» del listado).</summary>
    [SupplyParameterFromQuery(Name = "anadir")] public bool Anadir { get; set; }

    /// <summary><c>?editar={requisito}</c> abre el panel de ese requisito (enlace de «Editar» del listado).</summary>
    [SupplyParameterFromQuery(Name = "editar")] public Guid? Editar { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorPlantillasRequisitos Resolutor { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private readonly SerieDeLecturas _serie = new();
    private PlantillaRequisitosDto? _plantilla;
    private ReferenciasPlantillas _refs = new(
        new Dictionary<Guid, string>(), new Dictionary<Guid, string>(), new Dictionary<Guid, string>(),
        new Dictionary<Guid, string>(), new Dictionary<Guid, Application.TiposDocumento.Queries.ObtenerTiposDocumento.TipoDocumentoListaDto>());

    private bool _cargando = true;
    private bool _puedeEscribir;
    private bool _errorCarga;
    private Guid _idConError;
    private bool _drawerVisible;
    private bool _aperturaPorEnlaceHecha;
    private bool PuedeEditar => _plantilla is { Activa: true, PuedeEditar: true } && _plantilla.Id == Id;
    private RequisitoPlantillaDto? _editando;
    private RequisitoPlantillaDto? _retirando;
    private bool _enProgreso;
    private string? _errorRetirar;

    private IReadOnlyList<RequisitoPlantillaDto> Activos => _plantilla?.Requisitos.Where(r => r.Activo).ToList() ?? [];

    private string _busqueda = string.Empty;

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda);

    /// <summary>Los activos que casan con el buscador, por nombre, otro nombre del documento, descripción o criterio.</summary>
    private IReadOnlyList<RequisitoPlantillaDto> Visibles =>
        string.IsNullOrWhiteSpace(_busqueda) ? Activos : Activos.Where(r => Casa(r, _busqueda.Trim())).ToList();

    private bool Casa(RequisitoPlantillaDto r, string texto)
    {
        var alias = _refs.Tipos.TryGetValue(r.TipoDocumentoId, out var tipo) ? tipo.Aliases : [];
        return new[] { NombreRequisito(r), Descripcion(r), Criterio(r) }.Concat(alias)
            .Any(c => c is not null && System.Globalization.CultureInfo.CurrentCulture.CompareInfo.IndexOf(
                c, texto, System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0);
    }

    private string? Descripcion(RequisitoPlantillaDto r) =>
        _refs.Tipos.TryGetValue(r.TipoDocumentoId, out var tipo) && !string.IsNullOrWhiteSpace(tipo.Descripcion) ? tipo.Descripcion : null;

    // Solo el criterio escrito en el requisito: es el único con el que se valida (ObtenerCriterioAceptacionInboundQuery).
    private static string? Criterio(RequisitoPlantillaDto r) => string.IsNullOrWhiteSpace(r.Criterio) ? null : r.Criterio;

    // Lo legal (nivel N1, venga del origen que venga) no deja de bloquear el acceso.
    private bool PuedeCambiar(RequisitoPlantillaDto r) =>
        _puedeEscribir && PuedeEditar && !_enProgreso && r.Origen != OrigenRequisito.LegalN1
        && !(r.NivelOrigen == NivelExigencia.N1 && r.BloqueaAcceso);

    // Edita solo «Obligatorio». Lo demás se devuelve tal como se leyó; bloqueo de pago, base normativa y período de liquidación
    // se conservan al omitirlos (AtributosRequisito). La Version leída impide pisar un cambio ajeno.
    private async Task CambiarObligatorioAsync(Guid requisitoId, bool obligatorio)
    {
        // El requisito y la Version salen de la misma lectura, sin esperas en medio: una relectura en curso no puede
        // juntar datos viejos con la Version nueva.
        var plantilla = _plantilla;
        var r = plantilla?.Requisitos.FirstOrDefault(x => x.Id == requisitoId);
        if (plantilla is null || r is null || !PuedeCambiar(r) || r.BloqueaAcceso == obligatorio)
            return;
        var version = plantilla.Version;

        _enProgreso = true;
        try
        {
            var atributos = new AtributosRequisito(r.Origen, r.ModoVigencia, r.VigenciaMeses, r.ToleranciaDias, obligatorio,
                r.Criterio, r.SePideA, r.TiposContratacion, r.Equivalencias, r.AmbitoDocumento);
            Domain.Common.Result resultado;
            using (await _serie.TomarAsync(CancellationToken.None))
                resultado = await Mediator.Send(new EditarRequisitoPlantillaCommand(plantilla.Id, r.Id, atributos, version));

            if (resultado.EsExitoso)
                ToastService.Mostrar(Textos["ToastRequisitoGuardado"], TonoToast.Exito);
            else
                ToastService.Mostrar(resultado.Error.Mensaje, TonoToast.Error);
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorGuardar"], TonoToast.Error);
        }

        // Se relee siempre: la casilla tiene que enseñar lo guardado, también cuando el cambio falló.
        await CargarAsync();
        _enProgreso = false;
    }

    private string NombrePlantilla => _plantilla is null ? string.Empty
        : _plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
            ? Textos["NombreExigencias", _refs.NombreDe(_plantilla.Tipo, _plantilla.ReferenciaId) ?? Textos["ReferenciaNoDisponible"].Value].Value
            : _refs.NombreDe(_plantilla.Tipo, _plantilla.ReferenciaId) ?? Textos["ReferenciaNoDisponible"].Value;

    private string KickerPlantilla => _plantilla is null ? Textos["Kicker"].Value : Textos["KickerPlantilla", NombrePlantilla].Value;

    protected override async Task OnInitializedAsync() =>
        _puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);

    protected override async Task OnParametersSetAsync()
    {
        // Con un error de carga previo, un Id nuevo sí se vuelve a leer; el mismo Id espera al botón «Reintentar».
        if (_plantilla?.Id == Id || (_errorCarga && Id == _idConError))
            return;
        _plantilla = null;
        _drawerVisible = false;
        _retirando = null;
        _aperturaPorEnlaceHecha = false;
        await CargarAsync();
    }

    // Cada carga lleva su generación: solo la última cuenta. Comparar el Id no basta, porque en A → B → A la primera
    // lectura de A coincide con el Id vigente y su error o su resultado tardío pisaría el de la última.
    private int _generacion;

    private async Task CargarAsync()
    {
        var generacion = ++_generacion;
        var id = Id;
        _cargando = _plantilla is null;
        _errorCarga = false;
        try
        {
            using (await _serie.TomarAsync(CancellationToken.None))
            {
                var referencias = await Resolutor.CargarAsync();
                var plantilla = await Mediator.Send(new ObtenerPlantillaRequisitosPorIdQuery(id));
                if (generacion != _generacion) return;
                _refs = referencias;
                _plantilla = plantilla;
            }

            if ((Anadir || Editar.HasValue) && await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion)
                && generacion == _generacion)
                AbrirPorEnlace();
        }
        catch (Exception)
        {
            if (generacion != _generacion) return;
            _errorCarga = true;
            _idConError = id;
        }
        finally
        {
            if (generacion == _generacion) _cargando = false;
        }
    }

    // Los enlaces del listado traen ?anadir o ?editar: se atienden una sola vez, después de la primera carga.
    private void AbrirPorEnlace()
    {
        if (_aperturaPorEnlaceHecha || !PuedeEditar || _plantilla is null)
            return;
        _aperturaPorEnlaceHecha = true;
        if (Editar is { } requisitoId && _plantilla.Requisitos.FirstOrDefault(r => r.Id == requisitoId && r.Activo && r.Origen != OrigenRequisito.LegalN1) is { } r)
            AbrirEditar(r);
        else if (Anadir)
            AbrirAlta();
    }

    private string NombreRequisito(RequisitoPlantillaDto r) =>
        _refs.Tipos.TryGetValue(r.TipoDocumentoId, out var tipo) ? tipo.Nombre : Textos["RequisitoNoDisponible"].Value;

    /// <summary>Si el documento no es general, a quién se le pide de menos que a todos y cuántas equivalencias tiene; nulo si no hay nada que matizar.</summary>
    private string? Matices(RequisitoPlantillaDto r)
    {
        var partes = new List<string>(4);
        if (r.AmbitoDocumento != AmbitoDocumentoRequisito.GeneralTec)
            partes.Add(Textos["BadgeAmbitoDocumento", Textos[PlantillaRequisitosUi.ClaveAmbitoDocumento(r.AmbitoDocumento)]].Value);
        if (r.Entidad == EntidadRequisito.Trabajador && r.TiposContratacion != CaeManager.Domain.Trabajadores.TiposContratacion.Todos)
            partes.Add(Textos["BadgeContratacion", TextoContrataciones(r)].Value);
        // El país solo determina los requisitos de la Empresa contratista. Para el Trabajador decide la modalidad de contratación
        // (decisión del 2026-11-17).
        if (r.Entidad == EntidadRequisito.Empresa && r.SePideA != DestinatarioRequisito.Todos)
            partes.Add(Textos[PlantillaRequisitosUi.ClaveDestinatario(r.SePideA)].Value);
        if (r.Equivalencias.Count > 0)
            partes.Add(Textos["BadgeEquivalencias", r.Equivalencias.Count].Value);
        return partes.Count == 0 ? null : string.Join(" · ", partes);
    }

    private string TextoContrataciones(RequisitoPlantillaDto r) =>
        string.Join(", ", PlantillaRequisitosUi.Contrataciones.Where(c => r.TiposContratacion.Incluye(c)).Select(c => Textos[PlantillaRequisitosUi.ClaveContratacion(c)].Value));

    private void AbrirAlta()
    {
        _editando = null;
        _drawerVisible = true;
    }

    private void AbrirEditar(RequisitoPlantillaDto requisito)
    {
        _editando = requisito;
        _drawerVisible = true;
    }

    private void CerrarDrawer(bool visible)
    {
        if (!visible)
            _drawerVisible = false;
    }

    private async Task GuardadoAsync(bool alta)
    {
        _drawerVisible = false;
        ToastService.Mostrar(Textos[alta ? "ToastRequisitoAnadido" : "ToastRequisitoGuardado"], TonoToast.Exito);
        // Hasta releer no se cambia nada: las filas que se ven son las de antes de guardar.
        _enProgreso = true;
        await CargarAsync();
        _enProgreso = false;
    }

    // Solo ante un conflicto de versión (el panel avisa con OnFallo): la plantilla cambió desde que se leyó.
    // Los demás errores se quedan dentro del panel, con lo escrito.
    private async Task RefrescarTrasFalloAsync(string mensaje)
    {
        var anterior = _editando;
        var id = Id;
        await CargarAsync();
        if (id != Id) return;

        // Si solo cambió otra fila, se puede conservar el borrador sin pisar cambios ajenos al reintentar.
        // La igualdad del record compara las listas por referencia.
        var actual = _plantilla?.Requisitos.FirstOrDefault(r => r.Id == anterior?.Id);
        if (_errorCarga || !PuedeEditar || anterior is null || actual is null
            || !anterior.Equivalencias.SequenceEqual(actual.Equivalencias)
            || (anterior with { Equivalencias = actual.Equivalencias }) != actual)
        {
            _drawerVisible = false;
            ToastService.Mostrar(mensaje, TonoToast.Error);
            return;
        }
        _editando = actual;
    }

    private void CerrarRetirar(bool visible)
    {
        if (visible)
            return;
        _retirando = null;
        _errorRetirar = null;
    }

    private async Task RetirarAsync()
    {
        if (_retirando is not { } requisito || !PuedeEditar || _plantilla is null)
            return;

        _enProgreso = true;
        _errorRetirar = null;
        try
        {
            var resultado = await Mediator.Send(new RetirarRequisitoPlantillaCommand(_plantilla.Id, requisito.Id, _plantilla.Version));
            if (!resultado.EsExitoso && resultado.Error.Codigo != ConcurrenciaOptimista.CodigoConflicto)
            {
                // Cualquier otro error se queda dentro del diálogo.
                _errorRetirar = resultado.Error.Mensaje;
                return;
            }

            if (!resultado.EsExitoso)
            {
                _retirando = null;
                _errorRetirar = null;
                ToastService.Mostrar(resultado.Error.Mensaje, TonoToast.Error);
                await CargarAsync();
                return;
            }

            _retirando = null;
            ToastService.Mostrar(Textos["ToastRequisitoRetirado"], TonoToast.Exito);
            await CargarAsync();
        }
        catch (Exception)
        {
            _errorRetirar = Textos["ErrorGuardar"];
        }
        finally
        {
            _enProgreso = false;
        }
    }
}
