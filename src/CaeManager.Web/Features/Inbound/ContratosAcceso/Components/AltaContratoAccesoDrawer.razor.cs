using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Services;
using FluentValidation;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

public partial class AltaContratoAccesoDrawer
{
    private const string PasoEmpresa = "empresa";
    private const string PasoContrato = "contrato";
    private const string PasoRequisitos = "requisitos";
    private const string CampoEmpresa = nameof(CrearContratoAccesoCommand.EmpresaContratistaId);
    private const string CampoContacto = nameof(CrearContratoAccesoCommand.ContactoNombre);
    private const string CampoCorreo = nameof(CrearContratoAccesoCommand.ContactoCorreo);
    private const string CampoCentro = nameof(CrearContratoAccesoCommand.CentroId);
    private const string CampoNombre = nameof(CrearContratoAccesoCommand.Nombre);
    private const string CampoInicio = nameof(CrearContratoAccesoCommand.FechaInicio);
    private const string CampoFin = nameof(CrearContratoAccesoCommand.FechaFin);
    private const string CampoNotas = nameof(CrearContratoAccesoCommand.Notas);
    private const string CampoCupoTrabajadores = "Condiciones.CupoTrabajadores";
    private const string CampoCupoSubcontratista = "Condiciones.CupoTrabajadoresSubcontratista";
    private const string CampoCupoSubcontratas = "Condiciones.CupoSubcontratas";
    private const string CampoNivel = "Condiciones.NivelMaxSubcontrata";
    private const string CampoMotivo = "Condiciones.MotivoCupo";
    private const int MaximoContratosVisibles = 5;
    private const int CentrosSinBuscador = 8;

    private static readonly string[] PasosEnOrden = [PasoEmpresa, PasoContrato, PasoRequisitos];
    private static readonly string[] CamposDeLaEmpresa = [CampoEmpresa, CampoContacto, CampoCorreo];
    private static readonly string[] CamposDeLimites =
        [CampoCupoTrabajadores, CampoCupoSubcontratista, CampoCupoSubcontratas, CampoNivel, CampoMotivo, CampoNotas];

    [Parameter] public bool Visible { get; set; }
    [Parameter] public EventCallback<bool> VisibleChanged { get; set; }

    /// <summary>El contrato desde el que se da de alta de nuevo (un Finalizado): precarga Empresa contratista y Centro.</summary>
    [Parameter] public ContratoAccesoFila? Origen { get; set; }

    [Parameter] public EventCallback<Guid> OnCreado { get; set; }
    [Parameter] public EventCallback<int> OnCreados { get; set; }
    [Parameter] public EventCallback OnConfirmacionIncierta { get; set; }

    private IReadOnlyList<PasoDefinicion> _pasos = [];
    private IReadOnlyList<EmpresaContratistaOpcionDto> _empresas = [];
    private IReadOnlyList<CentroParaAltaContratoAccesoDto> _centros = [];
    private IReadOnlyList<ContratoAccesoDto> _contratos = [];
    private AltaEmpresaContratistaFormulario? _altaEmpresa;
    private RequisitosDelAltaPaso? _pasoRequisitos;
    private readonly HashSet<string> _completados = [];
    private readonly Dictionary<string, string> _errores = [];
    private readonly HashSet<Guid> _elegidos = [];

    // Centros con contrato general en los que, aun así, se crea un contrato propio.
    private readonly HashSet<Guid> _propios = [];
    private readonly Dictionary<Guid, RequisitosDelCentro> _requisitos = [];
    private string _paso = PasoEmpresa;
    private string _empresaId = string.Empty;
    private string _buscaCentro = string.Empty;
    private string _nombre = string.Empty;
    private string _tipo = string.Empty;
    private string _propiaActividad = string.Empty;
    private string _nivel = ContratoAccesoUi.NivelPropuesto;
    private string _cupoTrabajadores = string.Empty;
    private string _cupoSubcontratista = string.Empty;
    private string _cupoSubcontratas = string.Empty;
    private string _motivoCupo = string.Empty;
    private sealed class FechasParticipacion
    {
        public DateOnly? Inicio { get; set; }
        public DateOnly? Fin { get; set; }
        public bool InicioInvalido { get; set; }
        public bool FinInvalido { get; set; }
    }

    private readonly Dictionary<Guid, FechasParticipacion> _periodos = [];

    private bool AdmitePeriodo(Guid id) => SeAsigna(id) || (_comoGeneral && GeneralDe(id) is null);

    private void Acotar(Guid id, bool marcado)
    {
        if (marcado)
            _periodos[id] = new();
        else
            _periodos.Remove(id);
    }

    private PeriodoEnGeneral? PeriodoDe(Guid id)
    {
        if (!AdmitePeriodo(id) || !_periodos.TryGetValue(id, out var fechas)
            || fechas.InicioInvalido || fechas.FinInvalido || fechas.Inicio is not { } inicio
            || fechas.Fin is not { } fin || fin < DiaDeNegocio.Hoy())
            return null;
        var general = GeneralDe(id);
        var periodo = new PeriodoEnGeneral(inicio, fin);
        return (general?.InicioComun ?? _inicio) is { } desde && periodo.CabeEn(desde, general is null ? _fin : general.FinComun)
            ? periodo : null;
    }

    private readonly Dictionary<Guid, string> _notasPorCentro = [];

    private string? NotaDe(Guid centroId) =>
        _notasPorCentro.TryGetValue(centroId, out var nota) && !string.IsNullOrWhiteSpace(nota) ? nota.Trim() : null;
    private string _contactoNombre = string.Empty;
    private string _contactoCorreo = string.Empty;
    private DateOnly? _inicio;
    private DateOnly? _fin;
    private bool _inicioNoValido;
    private bool _finNoValido;
    private bool _comoGeneral;
    private bool _limitesAbiertos;
    private bool _altaEmpresaAbierta;
    private bool _cargandoOpciones;
    private readonly SerieDeLecturas _lecturasOpciones = new();
    private int _generacionOpciones;
    private string? _errorOpciones;
    private bool _cargandoRequisitos;
    private bool _guardando;
    private Func<Task>? _repetirAlta;
    private Guid _operacionAltaId;
    private bool _confirmacionIncierta;
    private bool _eraVisible;
    private bool _altaEmpresaEnCurso;
    private bool _avisoAltaEmpresaSinTerminar;
    private string? _mensajeError;

    private EmpresaContratistaOpcionDto? EmpresaActual =>
        Guid.TryParse(_empresaId, out var id) ? _empresas.FirstOrDefault(e => e.Id == id) : null;

    private string? AvisoIncertidumbre => _confirmacionIncierta ? Textos["AltaConfirmacionIncierta"].Value : null;
    private string? MensajeFormulario => AvisoIncertidumbre is { } aviso
        ? _mensajeError is null ? aviso : $"{aviso} {_mensajeError}"
        : _errorOpciones ?? _mensajeError;
    private bool SuperaMaximo => _elegidos.Count > CrearContratosAccesoCommand.MaximoCentros;
    private string AvisoMaximo => Textos["AltaMaximoCentros", CrearContratosAccesoCommand.MaximoCentros].Value;
    private int ErroresDeLimites => CamposDeLimites.Count(_errores.ContainsKey);
    private bool VariosClientes => _centros.Select(c => c.ClienteEmpresarialId).Distinct().Skip(1).Any();

    private IReadOnlyList<CentroParaAltaContratoAccesoDto> CentrosElegidos => [.. _centros.Where(c => _elegidos.Contains(c.Id))];

    private IReadOnlyList<RequisitosDelCentro> RequisitosElegidos =>
        [.. CentrosElegidos.Where(c => _requisitos.ContainsKey(c.Id)).Select(c => _requisitos[c.Id])];

    // Un Centro ya elegido no desaparece de la lista aunque no coincida con lo buscado.
    private IEnumerable<CentroParaAltaContratoAccesoDto> CentrosVisibles => _centros.Where(c =>
        string.IsNullOrWhiteSpace(_buscaCentro) || _elegidos.Contains(c.Id)
        || c.Nombre.Contains(_buscaCentro.Trim(), StringComparison.CurrentCultureIgnoreCase));

    // El alta es de un solo Cliente: el del primer Centro elegido.
    private bool DelMismoCliente(CentroParaAltaContratoAccesoDto centro) =>
        CentrosElegidos.FirstOrDefault() is not { } primero || primero.ClienteEmpresarialId == centro.ClienteEmpresarialId;

    private static bool EnVigor(ContratoAccesoDto contrato) =>
        contrato.EstaAbierto && (contrato.FechaFin is not { } fin || fin >= DiaDeNegocio.Hoy());

    // Con uno en curso y otro que empieza más tarde, el que ya ha empezado.
    private ContratoAccesoDto? GeneralDe(Guid centroId) => _contratos.Where(c => c.CentroId == centroId && c.ContratoGeneralId is not null
            && c.EstaAbierto && !(c.FinComun < DiaDeNegocio.Hoy()))
        .OrderBy(c => c.InicioComun).ThenByDescending(c => c.Id == c.ContratoGeneralId).FirstOrDefault();

    private DateOnly? InicioDelContratoEn(Guid centroId) =>
        PeriodoDe(centroId)?.Inicio ?? (SeAsigna(centroId) ? GeneralDe(centroId)!.InicioComun : _inicio);

    private bool SeAsigna(Guid centroId) => !_propios.Contains(centroId) && GeneralDe(centroId) is not null;
    private bool HayPropio => _elegidos.Any(id => !SeAsigna(id));
    private bool HayAsignado => _elegidos.Any(SeAsigna);
    private bool PuedeSerGeneral => _elegidos.Any(id => GeneralDe(id) is null);

    private bool YaEstaEnElGeneral(ContratoAccesoDto general) => EmpresaActual is { } empresa
        && _contratos.Any(c => c.ContratoGeneralId == general.ContratoGeneralId && c.EmpresaContratistaId == empresa.Id && c.EstaAbierto);

    private IReadOnlyList<ContratoAccesoDto> ContratosDeLaEmpresa => EmpresaActual is not { } empresa ? []
        : [.. _contratos.Where(c => c.EmpresaContratistaId == empresa.Id && c.EstaAbierto).OrderBy(c => NombreDelCentro(c.CentroId), StringComparer.CurrentCulture)];

    // La misma condición con la que el comando exige nombre: ya hay un contrato en vigor de esta Empresa contratista en el Centro.
    private IReadOnlyList<CentroParaAltaContratoAccesoDto> CentrosConContrato => EmpresaActual is not { } empresa ? []
        : [.. CentrosElegidos.Where(centro => !SeAsigna(centro.Id)
            && _contratos.Any(c => c.CentroId == centro.Id && c.EmpresaContratistaId == empresa.Id && EnVigor(c)))];

    private bool NombreObligatorio => CentrosConContrato.Count > 0;
    private string CentrosQueRepiten => string.Join(", ", CentrosConContrato.Select(c => c.Nombre));

    private string NombreDelCentro(Guid centroId) => _centros.FirstOrDefault(c => c.Id == centroId)?.Nombre ?? Textos["AltaCentro"].Value;

    private string TituloDelContrato(ContratoAccesoDto c) => c.ContratoGeneralId is not null ? Textos["ContratoGeneral"].Value
        : c.Tipo is { } tipo ? Textos[ContratoAccesoUi.ClaveTipo(tipo)].Value : Textos["PasoContrato"].Value;

    private string DescripcionDelContrato(ContratoAccesoDto c) => string.Join(" · ", new[]
        { TituloDelContrato(c), c.Nombre, ContratoAccesoUi.Rango(c.FechaInicio, c.FechaFin, Textos) }.Where(t => !string.IsNullOrWhiteSpace(t)));

    private string DescripcionDelGeneral(ContratoAccesoDto general)
    {
        var nombres = _contratos.Where(c => c.ContratoGeneralId == general.ContratoGeneralId && c.EstaAbierto).Select(c => c.EmpresaContratistaId).Distinct()
            .Select(id => _empresas.FirstOrDefault(e => e.Id == id)?.RazonSocial).OfType<string>().Order(StringComparer.CurrentCulture).ToList();
        var partes = new List<string>
        {
            Textos["AltaGeneralResumen", general.Tipo is { } tipo ? Textos[ContratoAccesoUi.ClaveTipo(tipo)].Value : Textos["ContratoGeneral"].Value,
                ContratoAccesoUi.Rango(general.InicioComun, general.FinComun, Textos)].Value,
        };
        if (nombres.Count > 0)
            partes.Add(Textos["AltaGeneralEmpresas", string.Join(", ", nombres)].Value);
        partes.Add(Textos["AltaGeneralLimites", string.Join(", ", ContratoAccesoUi.TextosLimites(general, Textos))].Value);
        return string.Join(" ", partes);
    }

    private string AyudaCentros
    {
        get
        {
            var propios = _elegidos.Count(id => !SeAsigna(id));
            return (propios, HayAsignado) switch
            {
                (0, false) => Textos["AltaCentrosAyuda"].Value,
                (0, true) => Textos["AltaCentrosSoloAsigna"].Value,
                (_, true) => Textos["AltaCentrosMezcla", propios].Value,
                (1, false) => Textos["AltaCentrosAyuda"].Value,
                _ => Textos["AltaAvisoAgrupada", propios].Value,
            };
        }
    }

    private string? Subtitulo
    {
        get
        {
            if (_paso == PasoEmpresa || EmpresaActual is not { } empresa)
                return null;
            if (_paso == PasoContrato)
                return empresa.Cif is { Length: > 0 } cif ? $"{empresa.RazonSocial} · {cif}" : empresa.RazonSocial;
            var tipo = !HayPropio ? Textos["ContratoGeneral"].Value
                : Enum.TryParse<TipoContratoAcceso>(_tipo, out var t) ? Textos[ContratoAccesoUi.ClaveTipo(t)].Value : null;
            var centros = CentrosElegidos.Count == 1 ? CentrosElegidos[0].Nombre : Textos["AltaVariosCentros", CentrosElegidos.Count].Value;
            return string.Join(" · ", new[] { empresa.RazonSocial, tipo, HayPropio ? _nombre.Trim() : null, centros }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }
    }

    private string TextoGuardar => (HayPropio, HayAsignado) switch
    {
        (false, true) => Textos["AltaBotonAsignar"].Value,
        (true, true) => Textos["AltaBotonDarDeAltaYAsignar"].Value,
        _ => _elegidos.Count > 1 ? Textos["AltaBotonAgrupada", _elegidos.Count].Value : Textos["BotonDarDeAltaContrato"].Value,
    };

    protected override async Task OnParametersSetAsync()
    {
        _pasos =
        [
            new(PasoEmpresa, Textos["PasoEmpresa"].Value),
            new(PasoContrato, Textos["PasoContrato"].Value),
            new(PasoRequisitos, Textos["PasoRequisitos"].Value),
        ];

        // Cada apertura parte de cero (o del contrato de origen) y vuelve a leer las opciones.
        // _eraVisible se fija antes del await: un re-render durante la carga no debe volver a iniciar el alta y borrar lo escrito.
        var abriendo = Visible && !_eraVisible;
        if (!Visible && _eraVisible) _generacionOpciones++;
        _eraVisible = Visible;
        if (abriendo)
            await IniciarAsync();
    }

    private async Task CambiarVisibilidadAsync(bool visible)
    {
        var recargarAlCerrar = !visible && _confirmacionIncierta;
        await VisibleChanged.InvokeAsync(visible);
        if (recargarAlCerrar)
            await OnConfirmacionIncierta.InvokeAsync();
    }

    private async Task IniciarAsync()
    {
        _paso = PasoEmpresa;
        _completados.Clear();
        _errores.Clear();
        _elegidos.Clear();
        _propios.Clear();
        _periodos.Clear();
        _requisitos.Clear();
        _repetirAlta = null;
        _operacionAltaId = IdentificadorEntidad.Nuevo();
        _confirmacionIncierta = _comoGeneral = _limitesAbiertos = _altaEmpresaAbierta = false;
        _mensajeError = null;
        _empresaId = Origen?.Contrato.EmpresaContratistaId.ToString() ?? string.Empty;
        _buscaCentro = _nombre = _tipo = _propiaActividad = string.Empty;
        _cupoTrabajadores = _cupoSubcontratista = _cupoSubcontratas = _motivoCupo = string.Empty;
        _notasPorCentro.Clear();
        // El contacto no se precarga del contrato de origen: es de cada alta, y la fila del listado no lo trae.
        _contactoNombre = _contactoCorreo = string.Empty;
        // El alta propone el nivel por defecto (DECISION_LOG 3585); se puede cambiar o dejar sin fijar.
        _nivel = ContratoAccesoUi.NivelPropuesto;
        _inicio = _fin = null;
        _inicioNoValido = _finNoValido = false;
        _altaEmpresaEnCurso = _avisoAltaEmpresaSinTerminar = false;
        _altaEmpresa?.Limpiar();

        _empresas = [];
        _centros = [];
        _contratos = [];
        await CargarOpcionesAsync();
    }

    private async Task CargarOpcionesAsync()
    {
        var generacion = ++_generacionOpciones;
        _cargandoOpciones = true;
        _errorOpciones = null;
        var error = Textos["ErrorCargaOpciones"];
        try
        {
            // Empresas contratistas: las Empresas contraparte del Tenant actual (B-06). Una que no esté se da de alta en el
            // mismo paso (AltaEmpresaContratistaFormulario), que coteja el CIF con las Empresas que ya usan TALVEG (B-07c).
            using var turno = await _lecturasOpciones.TomarAsync(CancellationToken.None);
            if (generacion != _generacionOpciones) return;
            if (_empresas.Count == 0)
            {
                var empresas = await Mediator.Send(new ObtenerEmpresasContratistasQuery());
                if (generacion != _generacionOpciones) return;
                _empresas = empresas;
            }
            error = TextosCentros["ErrorCargaCentros"];
            var centros = await Mediator.Send(new ObtenerCentrosParaAltaContratoAccesoQuery());
            if (generacion != _generacionOpciones) return;
            error = Textos["ErrorCargaTitulo"];
            var contratos = await Mediator.Send(new ObtenerContratosAccesoQuery { SoloIndice = true });
            if (generacion != _generacionOpciones) return;
            _centros = centros;
            _contratos = contratos;
            if (Origen?.Contrato.CentroId is { } centroId && _centros.Any(c => c.Id == centroId))
                _elegidos.Add(centroId);
        }
        catch (Exception)
        {
            if (generacion == _generacionOpciones) _errorOpciones = error;
        }
        finally
        {
            if (generacion == _generacionOpciones) _cargandoOpciones = false;
        }
    }

    private void AlternarCentro(Guid centroId, bool marcado)
    {
        _mensajeError = null;
        _errores.Remove(CampoCentro);
        _errores.Remove(CampoNombre);
        if (!marcado)
        {
            _elegidos.Remove(centroId);
            _notasPorCentro.Remove(centroId);
            _propios.Remove(centroId);
            _periodos.Remove(centroId);
        }
        else if (_centros.FirstOrDefault(c => c.Id == centroId) is { } centro && DelMismoCliente(centro))
            _elegidos.Add(centroId);
        if (!PuedeSerGeneral)
            _comoGeneral = false;
    }

    private void ElegirPropio(Guid centroId, bool propio)
    {
        _mensajeError = null;
        _errores.Remove(CampoCentro);
        _errores.Remove(CampoNombre);
        _notasPorCentro.Remove(centroId);
        _periodos.Remove(centroId);
        if (propio)
            _propios.Add(centroId);
        else
            _propios.Remove(centroId);
    }

    // Los límites de un contrato general valen para todas las que se asignen después: se enseñan al marcarlo.
    private void MarcarComoGeneral(bool marcado)
    {
        _comoGeneral = marcado;
        if (!marcado)
            foreach (var id in _elegidos.Where(id => !SeAsigna(id)))
                _periodos.Remove(id);
        _limitesAbiertos |= marcado;
    }

    private bool HayCambiosSinGuardar =>
        !string.IsNullOrEmpty(_nombre) || !string.IsNullOrEmpty(_tipo) || !string.IsNullOrEmpty(_propiaActividad) || _nivel != ContratoAccesoUi.NivelPropuesto
        || !string.IsNullOrEmpty(_cupoTrabajadores) || !string.IsNullOrEmpty(_cupoSubcontratista) || !string.IsNullOrEmpty(_cupoSubcontratas)
        || !string.IsNullOrEmpty(_motivoCupo) || _notasPorCentro.Values.Any(n => !string.IsNullOrEmpty(n)) || _inicio is not null || _fin is not null || _inicioNoValido || _finNoValido
        || !string.IsNullOrEmpty(_contactoNombre) || !string.IsNullOrEmpty(_contactoCorreo) || _comoGeneral || _propios.Count > 0 || _periodos.Count > 0
        || (_altaEmpresa?.HayDatosEscritos ?? false) || RequisitosElegidos.Any(r => r.HayCambios) || (_pasoRequisitos?.HayDatosEscritos ?? false)
        || (Origen is null ? !string.IsNullOrEmpty(_empresaId) || _elegidos.Count > 0
            : _empresaId != Origen.Contrato.EmpresaContratistaId.ToString() || _elegidos.Any(id => id != Origen.Contrato.CentroId));

    private string? MotivoSiguiente => _errorOpciones ?? (_altaEmpresaEnCurso ? Textos["AltaMotivoEmpresaEnCurso"].Value
        : _paso == PasoContrato && SuperaMaximo ? AvisoMaximo : null);

    private string? MotivoGuardar => AvisoIncertidumbre
        ?? (_cargandoRequisitos ? Textos["AltaMotivoCargandoRequisitos"].Value : SuperaMaximo ? AvisoMaximo : null);

    private string? ErrorDe(string campo) => _errores.GetValueOrDefault(campo);

    private async Task IrAPasoAsync(string paso)
    {
        // Hacia atrás siempre; hacia delante, solo a un paso ya recorrido y con el actual completo.
        var avanza = Array.IndexOf(PasosEnOrden, paso) > Array.IndexOf(PasosEnOrden, _paso);
        if (paso == _paso || (avanza && !_completados.Contains(paso) && !_completados.Contains(_paso)))
            return;
        if (!avanza)
        {
            if (PuedeSalirDelPaso())
                _paso = paso;
            return;
        }

        // De la Empresa contratista a los requisitos se pasa por el contrato, que puede depender de ella.
        while (_paso != paso)
        {
            var anterior = _paso;
            await SiguienteAsync();
            if (_paso == anterior)
                return;
        }
    }

    private async Task SiguienteAsync()
    {
        if (_cargandoOpciones || MotivoSiguiente is not null || !PuedeSalirDelPaso())
            return;

        _mensajeError = null;
        var campos = _paso == PasoEmpresa ? ValidarEmpresa() : ValidarContrato();
        if (!campos)
            return;

        _completados.Add(_paso);
        if (_paso == PasoEmpresa)
        {
            _paso = PasoContrato;
            return;
        }

        _paso = PasoRequisitos;
        await CargarRequisitosAsync();
    }

    private void Atras()
    {
        if (PuedeSalirDelPaso())
            _paso = _paso == PasoRequisitos ? PasoContrato : PasoEmpresa;
    }

    // Salir de un paso con un formulario a medias lo perdería: el propio formulario avisa y ofrece terminarlo o descartarlo.
    private bool PuedeSalirDelPaso()
    {
        if (_paso == PasoRequisitos)
            return _pasoRequisitos?.AvisarSiHayDatosSinTerminar() != true;
        if (_paso != PasoEmpresa)
            return true;
        if (_altaEmpresaEnCurso)
            return false;

        _avisoAltaEmpresaSinTerminar = _altaEmpresa?.HayDatosEscritos ?? false;
        return !_avisoAltaEmpresaSinTerminar;
    }

    private bool ValidarEmpresa()
    {
        foreach (var campo in CamposDeLaEmpresa)
            _errores.Remove(campo);
        if (EmpresaActual is null)
            _errores[CampoEmpresa] = Textos["AltaErrorEmpresa"];
        if (string.IsNullOrWhiteSpace(_contactoNombre))
            _errores[CampoContacto] = Textos["AltaErrorContacto"];
        if (!CorreoDeContacto.TieneFormatoValido(_contactoCorreo.Trim()))
            _errores[CampoCorreo] = Textos["AltaErrorCorreo"];
        return !CamposDeLaEmpresa.Any(_errores.ContainsKey);
    }

    private bool ValidarContrato()
    {
        foreach (var campo in _errores.Keys.Except(CamposDeLaEmpresa).ToList())
            _errores.Remove(campo);

        if (_elegidos.Count == 0)
            _errores[CampoCentro] = Textos["AltaErrorCentros"];
        else if (CentrosElegidos.Any(c => c.ClienteEmpresarialId == Guid.Empty))
            _errores[CampoCentro] = Textos["AltaCentroInvalido"];
        // El motivo ya está escrito junto a la elección de ese Centro.
        var yaAsignada = _elegidos.Any(id => SeAsigna(id) && YaEstaEnElGeneral(GeneralDe(id)!));

        if (HayPropio || _elegidos.Count == 0)
        {
            if (_inicio is null || _inicioNoValido)
                _errores[CampoInicio] = Textos["AltaErrorFecha"];
            if (_finNoValido)
                _errores[CampoFin] = Textos["AltaErrorFecha"];
            else if (_fin < _inicio)
                _errores[CampoFin] = Textos["AltaErrorFin"];
            if (NombreObligatorio && string.IsNullOrWhiteSpace(_nombre))
                _errores[CampoNombre] = Textos["AltaErrorNombre"];
            else if (_nombre.Trim().Length > ContratoAcceso.LongitudMaximaNombre)
                _errores[CampoNombre] = Textos["AltaErrorNombreLargo", ContratoAcceso.LongitudMaximaNombre];
            _ = Condiciones();
        }

        _errores.Remove(CampoNotas);
        if (_elegidos.Any(id => NotaDe(id)?.Length > ContratoAcceso.LongitudMaximaNotas))
            _errores[CampoNotas] = Textos["AltaNotasLargas", ContratoAcceso.LongitudMaximaNotas];
        return !yaAsignada && _periodos.Keys.All(id => PeriodoDe(id) is not null) && !_errores.Keys.Except(CamposDeLaEmpresa).Any();
    }

    // Nulo si algún límite no es válido: el error queda en su campo.
    private CondicionesContratoAccesoDatos? Condiciones()
    {
        if (!TryEntero(_cupoTrabajadores, CampoCupoTrabajadores, 1, out var cupoTrabajadores)
            | !TryEntero(_cupoSubcontratista, CampoCupoSubcontratista, 1, out var cupoSubcontratista)
            | !TryEntero(_cupoSubcontratas, CampoCupoSubcontratas, 0, out var cupoSubcontratas)
            | !TryEntero(_nivel, CampoNivel, 0, out var nivel))
            return null;

        var hayLimite = cupoTrabajadores is not null || cupoSubcontratista is not null || cupoSubcontratas is not null;
        if (hayLimite == string.IsNullOrWhiteSpace(_motivoCupo))
        {
            _errores[CampoMotivo] = hayLimite ? Textos["AltaErrorMotivo"] : Textos["AltaErrorMotivoSinLimite"];
            return null;
        }

        return new CondicionesContratoAccesoDatos(
            Tipo: Enum.TryParse<TipoContratoAcceso>(_tipo, out var tipo) ? tipo : null,
            PropiaActividad: Enum.TryParse<PropiaActividadContrato>(_propiaActividad, out var propia) ? propia : null,
            NivelMaxSubcontrata: nivel,
            CupoTrabajadores: cupoTrabajadores,
            CupoSubcontratas: cupoSubcontratas,
            MotivoCupo: hayLimite ? _motivoCupo.Trim() : null,
            CupoTrabajadoresSubcontratista: cupoSubcontratista);
    }

    // Un error de campo en un paso que no está a la vista no se puede corregir: se vuelve al paso del primer campo con error.
    private void IrAlPasoDelError()
    {
        if (_errores.Count > 0)
            _paso = CamposDeLaEmpresa.Any(_errores.ContainsKey) ? PasoEmpresa : PasoContrato;
    }

    // Lo que ya se leyó de un Centro se conserva con sus cambios al volver atrás y al reintentar.
    private async Task CargarRequisitosAsync()
    {
        _cargandoRequisitos = true;
        try
        {
            foreach (var centro in CentrosElegidos)
            {
                if (_requisitos.TryGetValue(centro.Id, out var previo) && previo.Pedidos is not null)
                    continue;

                var estado = new RequisitosDelCentro(centro.Id, centro.Nombre);
                _requisitos[centro.Id] = estado;
                try
                {
                    var pedidos = await Mediator.Send(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(centro.Id));
                    var tipos = await Mediator.Send(ObtenerTiposDocumentoParaIncluirQuery.ParaElAltaEn(centro.Id));
                    if (pedidos.EsExitoso)
                        estado.Cargar(pedidos.Valor, tipos ?? []);
                }
                catch (Exception)
                {
                    // Sin lectura, el paso lo dice y ofrece reintentar. El contrato pedirá igualmente lo configurado.
                }
            }
        }
        finally
        {
            _cargandoRequisitos = false;
        }
    }

    private IReadOnlyList<OpcionSelect> OpcionesEmpresa =>
        [.. _empresas.Select(e => new OpcionSelect(e.Id.ToString(), e.RazonSocial, e.Cif))];

    // El contacto es de la Empresa contratista elegida: si se cambia una ya elegida por otra (en el selector, o al dar de alta o
    // reutilizar otra por su CIF), el nombre y el correo escritos para la anterior se vacían, para que el contrato de la nueva no
    // se guarde con la persona de contacto de la anterior. Lo escrito antes de elegir ninguna se conserva.
    private void ElegirEmpresa(string empresaId)
    {
        if (EmpresaActual is not null && empresaId != _empresaId)
        {
            _contactoNombre = _contactoCorreo = string.Empty;
            _notasPorCentro.Clear();
            _periodos.Clear();
            _errores.Remove(CampoContacto);
            _errores.Remove(CampoCorreo);
        }

        _empresaId = empresaId;
    }

    // La Empresa contratista dada de alta (o la que ya tenía ese CIF) entra en la lista y queda elegida. Con el contacto ya escrito
    // se sigue al paso 2; si falta, se espera a que se escriba, sin señalar como error un campo al que aún no se ha llegado.
    private async Task EmpresaDadaDeAltaAsync(EmpresaContratistaDadaDeAlta empresa)
    {
        if (_empresas.All(e => e.Id != empresa.Id))
            _empresas = [.. _empresas.Append(new EmpresaContratistaOpcionDto(empresa.Id, empresa.RazonSocial, empresa.Cif))
                .OrderBy(e => e.RazonSocial, StringComparer.CurrentCulture).ThenBy(e => e.Id)];

        ElegirEmpresa(empresa.Id.ToString());
        _avisoAltaEmpresaSinTerminar = _altaEmpresaAbierta = false;
        _altaEmpresa = null;
        _errores.Remove(CampoEmpresa);
        Toasts.Mostrar(empresa.Reutilizada ? Textos["AltaEmpresaReutilizada", empresa.RazonSocial]
            : Textos["AltaEmpresaCreada", empresa.RazonSocial], TonoToast.Exito);
        if (!string.IsNullOrWhiteSpace(_contactoNombre) && !string.IsNullOrWhiteSpace(_contactoCorreo))
            await SiguienteAsync();
    }

    private async Task GuardarAsync()
    {
        if (_guardando || MotivoGuardar is not null || !PuedeSalirDelPaso())
            return;

        _mensajeError = null;
        if (!(ValidarEmpresa() & ValidarContrato()) || EmpresaActual is not { } empresa)
        {
            _paso = CamposDeLaEmpresa.Any(_errores.ContainsKey) ? PasoEmpresa : PasoContrato;
            return;
        }

        var centros = CentrosElegidos;
        var primerCentro = centros[0];
        // Todo asignado: las fechas y las condiciones son las del contrato general, que el servidor vuelve a leer.
        var condiciones = HayPropio ? Condiciones() : null;
        var inicio = HayPropio ? _inicio!.Value : GeneralDe(primerCentro.Id)!.InicioComun;

        _guardando = true;
        try
        {
            var primero = new CrearContratoAccesoCommand(
                primerCentro.ClienteEmpresarialId, primerCentro.Id, empresa.Id, inicio, HayPropio ? _fin : null,
                centros.Count == 1 ? NotaDe(primerCentro.Id) : null, condiciones,
                ContactoNombre: _contactoNombre.Trim(), ContactoCorreo: _contactoCorreo.Trim())
            {
                OperacionAltaId = _operacionAltaId,
                Nombre = HayPropio && !string.IsNullOrWhiteSpace(_nombre) ? _nombre.Trim() : null,
                ComoContratoGeneral = HayPropio && PuedeSerGeneral && _comoGeneral,
            };

            if (centros.Count > 1)
                await GuardarVariosAsync(new CrearContratosAccesoCommand(primero, [.. centros.Skip(1).Select(c => c.Id)])
                {
                    PorCentro = centros.ToDictionary(c => c.Id, c => new EleccionDelCentro(GeneralAlQueSeAsigna(c.Id))
                    {
                        YaTieneContratoGeneral = GeneralDe(c.Id) is not null,
                        Notas = NotaDe(c.Id),
                        Periodo = PeriodoDe(c.Id),
                        Requisitos = RequisitosDe(c.Id),
                    }),
                });
            else
                await GuardarUnoAsync(primero with
                {
                    AsignarAContratoGeneralId = GeneralAlQueSeAsigna(primerCentro.Id),
                    Periodo = PeriodoDe(primerCentro.Id),
                    Requisitos = RequisitosDe(primerCentro.Id),
                });
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            // La recarga puede adelantarse al COMMIT. Solo se puede repetir la orden original.
            _confirmacionIncierta = true;
            await OnConfirmacionIncierta.InvokeAsync();
        }
        catch (ValidationException ex)
        {
            SenalarErrores(ex);
        }
        catch (Exception)
        {
            _mensajeError = Textos["ErrorGuardar"];
        }
        finally
        {
            _guardando = false;
        }
    }

    private Guid? GeneralAlQueSeAsigna(Guid centroId) => SeAsigna(centroId) ? GeneralDe(centroId)!.ContratoGeneralId : null;

    private RequisitosDelAlta RequisitosDe(Guid centroId) =>
        _requisitos.TryGetValue(centroId, out var requisitos) ? requisitos.AComando() : new RequisitosDelAlta();

    private async Task ReintentarAltaAsync()
    {
        if (!_confirmacionIncierta || _guardando || _repetirAlta is null)
            return;

        _guardando = true;
        _mensajeError = null;
        try
        {
            await _repetirAlta();
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            await OnConfirmacionIncierta.InvokeAsync();
        }
        catch (Exception)
        {
            _mensajeError = Textos["ErrorGuardar"];
        }
        finally
        {
            _guardando = false;
        }
    }

    private async Task GuardarUnoAsync(CrearContratoAccesoCommand alta)
    {
        _repetirAlta = () => GuardarUnoAsync(alta);
        var resultado = await Mediator.Send(alta);
        if (resultado.EsExitoso)
            await OnCreado.InvokeAsync(resultado.Valor);
        else
            _mensajeError = resultado.Error.Mensaje;
    }

    private async Task GuardarVariosAsync(CrearContratosAccesoCommand alta)
    {
        _repetirAlta = () => GuardarVariosAsync(alta);
        var resultado = await Mediator.Send(alta);
        if (resultado.EsExitoso)
            await OnCreados.InvokeAsync(resultado.Valor);
        else if (CrearContratosAccesoCommand.IndiceDelFallo(resultado.Error) is { } indice)
            _mensajeError = Textos["AltaFalloCentro", NombreDelCentro(alta.CentroIds[indice]), resultado.Error.Mensaje];
        else if (resultado.Error.Codigo == "ContratoAcceso.CentroNoEncontrado")
            _mensajeError = Textos["AltaCentroOEmpresaNoEncontrados"];
        else
            _mensajeError = resultado.Error.Mensaje;
    }

    private void SenalarErrores(ValidationException ex)
    {
        foreach (var grupo in ex.Errors.GroupBy(e => e.PropertyName))
        {
            // Los cambios de requisitos no tienen un campo a la vista: su error se lee en el aviso del formulario.
            if (grupo.Key.StartsWith(nameof(CrearContratoAccesoCommand.Requisitos), StringComparison.Ordinal)
                || grupo.Key.StartsWith(nameof(CrearContratosAccesoCommand.PorCentro), StringComparison.Ordinal))
                _mensajeError = grupo.First().ErrorMessage;
            else
                _errores[grupo.Key == nameof(CrearContratosAccesoCommand.CentrosAdicionales) ? CampoCentro : grupo.Key] = grupo.First().ErrorMessage;
        }

        if (_errores.Count == 0)
            _mensajeError ??= Textos["ErrorGuardar"];
        IrAlPasoDelError();
    }

    // Un campo numérico vacío es «sin valor»; uno que no sirve se señala en su campo antes de llamar al comando.
    private bool TryEntero(string texto, string campo, int minimo, out int? valor)
    {
        valor = null;
        if (string.IsNullOrWhiteSpace(texto))
            return true;
        if (int.TryParse(texto, out var n) && n >= minimo)
        {
            valor = n;
            return true;
        }

        _errores[campo] = minimo > 0 ? Textos["AltaErrorNumeroPositivo"] : Textos["AltaNumeroInvalido"];
        return false;
    }
}
