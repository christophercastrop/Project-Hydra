using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.TrabajadoresContratistas.Components;

public partial class FichaTrabajadorContratistaDrawer
{
    private const string CampoEmpresa = "EmpresaContratista";
    private const string CampoContrato = "ContratoDelAlta";
    private const string CampoNombre = nameof(DarDeAltaTrabajadorContratistaCommand.Nombre);
    private const string CampoApellidos = nameof(DarDeAltaTrabajadorContratistaCommand.Apellidos);
    private const string CampoDni = nameof(DarDeAltaTrabajadorContratistaCommand.Dni);
    private const string CampoPuesto = nameof(DarDeAltaTrabajadorContratistaCommand.Puesto);

    private sealed record OpcionEmpresa(Guid Id, string Texto);

    /// <param name="Motivo">Por qué no se puede marcar; null si se puede.</param>
    private sealed record OpcionContrato(Guid ContratoId, string Centro, string Detalle, bool Asignado, bool Lleno, string? Motivo, bool SePuedeMarcar);

    [Parameter] public bool Visible { get; set; }
    [Parameter] public EventCallback<bool> VisibleChanged { get; set; }

    /// <summary>Null para dar de alta.</summary>
    [Parameter] public TrabajadorContratistaDto? Trabajador { get; set; }

    /// <summary>La lista ya leída: de ella salen el aviso de duplicado y las plazas ocupadas. No se pide nada más.</summary>
    [Parameter, EditorRequired] public IReadOnlyList<TrabajadorContratistaDto> Trabajadores { get; set; } = [];
    [Parameter, EditorRequired] public IReadOnlyList<ContratoAccesoFila> Contratos { get; set; } = [];

    /// <summary>Tras guardar, o si hay que volver a leer: la página recarga la lista.</summary>
    [Parameter] public EventCallback AlCambiar { get; set; }

    // Si se cierra sin esperar, la página conserva la lista y evita reutilizar esta ficha hasta que termine el envío.
    [Parameter] public EventCallback<bool> GuardandoChanged { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;

    private readonly InstantaneaFormulario _instantanea = new();
    private readonly HashSet<Guid> _destinos = [];
    private Dictionary<string, string> _errores = [];
    private IReadOnlyList<OpcionEmpresa> _empresas = [];
    private IReadOnlyList<OpcionContrato> _contratos = [];
    private bool _abierto;
    private DrawerFormulario? _formulario;
    private bool _guardando;
    private bool _pideRecargar;
    // Un guardado sin respuesta: no se vuelve a guardar hasta leer la lista otra vez, porque pudo quedar hecho.
    private bool _sinRespuesta;
    private string? _mensajeError;
    private string _empresaId = string.Empty;
    private string _contratoDelAlta = string.Empty;
    private string _nombre = string.Empty;
    private string _apellidos = string.Empty;
    private string _dni = string.Empty;
    private string _puesto = string.Empty;
    private string _tipoContratacion = nameof(TipoContratacion.CuentaAjena);

    private bool EsAlta => Trabajador is null;
    private bool PuedeCorregir => Trabajador?.Correccion is not null;
    private string Titulo => EsAlta ? Textos["DarDeAlta"] : PuedeCorregir ? Textos["EditarTrabajador"] : Textos["FichaTrabajador"];
    private bool HayCambiosSinGuardar => Visible && (EsAlta || PuedeCorregir) && _instantanea.Difiere(Valores());

    private string NombreEmpresa => Contratos.FirstOrDefault(f => f.Contrato.EmpresaContratistaId == Trabajador?.EmpresaContratistaId && f.EmpresaNombre is not null)
        ?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;

    private bool PuedeAsignar => EsAlta || Trabajador!.Correccion is { AdmiteAsignar: true };

    // Sin asignarlo a ninguno, el alta también queda ligada a un contrato: con más de uno, lo elige la persona.
    private bool PideContratoDelAlta => EsAlta && _destinos.Count == 0 && _contratos.Count > 1;

    private string CentrosLlenos => string.Join(", ", _contratos.Where(c => c.Lleno).Select(c => c.Centro).Distinct());

    // R5: el aviso no dice si hay credenciales. Sale siempre que cambia el documento, también de NIE a DNI.
    private bool DocumentoCambiado => PuedeCorregir && Trabajador!.Dni is { } anterior && Normalizado(_dni) != Normalizado(anterior);

    private bool SeGuardaComoPasaporte => CriterioDocumentoIdentidadTrabajador.Clasificar(_dni) is { EsValido: true, SeGuardaComoPasaporte: true };

    private static string? Normalizado(string documento) => ValidadorIdentificacion.Normalizar(documento);

    private object?[] Valores() =>
        [_empresaId, _contratoDelAlta, _nombre, _apellidos, _dni, _puesto, _tipoContratacion, string.Join(',', _destinos.Order())];

    protected override void OnParametersSet()
    {
        if (Visible && !_abierto)
            Preparar();
        _abierto = Visible;
    }

    private (Guid Persona, Guid Contrato)? _consulta;
    private IReadOnlyList<RequisitoQueSePideDto>? _requisitos;
    private bool _consultando;
    private int _apertura;

    private async Task ConsultarRequisitosAsync(Guid persona, Guid contrato)
    {
        if (_consultando)
            return;
        _consultando = true;
        var apertura = _apertura;
        _consulta = null;
        try
        {
            var resultado = await Mediator.Send(new ObtenerQueSeLePediraInboundQuery(contrato) { TrabajadorAsignadoId = persona });
            if (apertura != _apertura || !Visible || Trabajador?.TrabajadorId != persona)
                return;
            _consulta = (persona, contrato);
            _requisitos = resultado.EsFallido ? null : resultado.Valor.Trabajadores;
        }
        finally
        {
            _consultando = false;
        }
    }

    private void Preparar()
    {
        _apertura++;
        _consulta = null;
        _requisitos = null;
        _errores = [];
        _mensajeError = null;
        _pideRecargar = false;
        _sinRespuesta = false;
        _destinos.Clear();
        _contratoDelAlta = string.Empty;
        _nombre = Trabajador?.Nombre ?? string.Empty;
        _apellidos = Trabajador?.Apellidos ?? string.Empty;
        _dni = Trabajador?.Dni ?? string.Empty;
        _puesto = Trabajador?.Puesto ?? string.Empty;
        _tipoContratacion = nameof(TipoContratacion.CuentaAjena);
        _empresas = Contratos.Where(AdmiteEscritura)
            .GroupBy(f => f.Contrato.EmpresaContratistaId)
            .Select(g => g.FirstOrDefault(f => f.EmpresaNombre is not null) ?? g.First())
            .Select(f => new OpcionEmpresa(f.Contrato.EmpresaContratistaId, f.EmpresaCif is { Length: > 0 } cif
                ? Textos["EmpresaConCif", f.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value, cif]
                : f.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value))
            .OrderBy(e => e.Texto, StringComparer.CurrentCultureIgnoreCase).ToList();
        _empresaId = Trabajador?.EmpresaContratistaId.ToString() ?? string.Empty;
        _contratos = OpcionesDeContratos();
        _instantanea.Fijar(Valores());
    }

    // Orienta la pantalla. Quien decide es la base, que además exige el consentimiento de lectura.
    private static bool AdmiteEscritura(ContratoAccesoFila fila) =>
        !fila.CentroDeBaja && fila.Contrato is { Vinculado: true, Estado: EstadoContratoAcceso.Activo, FechaCierreReal: null, VigenteHoy: true }
        && (!fila.Contrato.ParticipacionesCargadas || fila.Contrato.Participaciones.Any(p =>
            p.EmpresaContratistaId == fila.Contrato.EmpresaContratistaId && p.Estado == EstadoParticipacionContrato.Activa
            && p.FechaAlta <= DiaDeNegocio.Hoy()));

    private IReadOnlyList<OpcionContrato> OpcionesDeContratos()
    {
        if (!Guid.TryParse(_empresaId, out var empresaId))
            return [];

        var asignaciones = (Trabajador?.Asignaciones ?? []).ToLookup(a => a.ContratoAccesoId);
        return Contratos
            .Where(f => f.Contrato.EmpresaContratistaId == empresaId)
            .Where(f => asignaciones.Contains(f.Contrato.Id) || (PuedeAsignar && AdmiteEscritura(f)))
            .Select(f => Opcion(f, asignaciones[f.Contrato.Id].ToList()))
            .OrderBy(o => o.Centro, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.ContratoId).ToList();
    }

    private OpcionContrato Opcion(ContratoAccesoFila fila, List<AsignacionDeTrabajadorContratistaDto> asignaciones)
    {
        var estados = asignaciones.Where(a => !a.Retirada).Select(a => a.Estado).ToList();
        var contrato = fila.Contrato;
        var ocupadas = Trabajadores.Count(t => t.Asignaciones.Any(
            a => a.ContratoAccesoId == contrato.Id && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada));
        // La base cuenta aparte a los Trabajadores de las subcontratistas y esta pantalla no los distingue: si las hay, o no se
        // sabe, se dice el límite sin la cuenta y decide la base.
        var haySubcontratistas = !contrato.ParticipacionesCargadas || contrato.Participaciones.Any(
            p => p.ParticipacionPadreId is not null && p.Estado == EstadoParticipacionContrato.Activa);
        var lleno = !fila.CentroDeBaja && estados.Count == 0 && !haySubcontratistas && contrato.CupoTrabajadores is { } cupo && ocupadas >= cupo;
        var asignado = estados.Contains(EstadoAsignacionTrabajadorContrato.Confirmada);
        // Un rechazo histórico puede seguir visible después de la retirada. Solo la Empresa contratista puede reponerlo.
        var retirada = asignaciones.Any(a => a.Retirada);
        var motivo = asignado ? Textos["YaAsignado"].Value
            : estados.Contains(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) ? Textos["SiguePorConfirmar"].Value
            : retirada ? Textos["RetiradaPorEmpresaContratista"].Value
            : fila.CentroDeBaja ? Textos["CentroDeBaja"].Value
            : lleno ? Textos["LimiteLleno"].Value
            : null;
        var plazas = contrato.CupoTrabajadores is not { } maximo ? Textos["SinLimite"].Value
            : haySubcontratistas ? Textos["LimiteSinCuenta", maximo].Value
            : Textos["PlazasOcupadas", ocupadas, maximo].Value;
        var rechazado = motivo is null && estados.Contains(EstadoAsignacionTrabajadorContrato.Rechazada) ? Textos["RechazadoAntes"].Value : null;
        var desde = Textos["ContratoDesde", contrato.FechaInicio.ToString("dd/MM/yyyy")].Value;
        return new OpcionContrato(contrato.Id, fila.CentroNombre ?? Textos["CentroNoDisponible"].Value,
            string.Join(" · ", new[] { desde, plazas, motivo ?? rechazado }.Where(t => t is not null)), asignado, lleno, motivo, motivo is null && PuedeAsignar && AdmiteEscritura(fila));
    }

    private void ElegirEmpresa(string valor)
    {
        if (_guardando) return;
        _empresaId = valor;
        _contratoDelAlta = string.Empty;
        _errores.Remove(CampoEmpresa);
        _errores.Remove(CampoContrato);
        _errores.Remove(CampoDni);
        _destinos.Clear();
        _contratos = OpcionesDeContratos();
        // Con un único contrato y plaza libre, el lienzo lo deja marcado.
        if (_contratos is [{ Motivo: null } unico])
            _destinos.Add(unico.ContratoId);
    }

    private void Alternar(Guid contratoId)
    {
        if (_guardando) return;
        if (!_destinos.Remove(contratoId))
            _destinos.Add(contratoId);
        _errores.Remove(CampoContrato);
    }

    private void Escribir(string campo, Action asignar)
    {
        // El comando ya lleva la copia enviada. Puede llegar una pulsación antes de que se pinten los campos deshabilitados.
        if (_guardando) return;
        asignar();
        _errores.Remove(campo);
    }

    private string? ErrorDe(string campo) => _errores.GetValueOrDefault(campo);

    private void ValidarDocumento()
    {
        if (!string.IsNullOrWhiteSpace(_dni) && ErrorDelDocumento() is { } error)
            _errores[CampoDni] = error;
    }

    private string? ErrorDelDocumento()
    {
        var documento = CriterioDocumentoIdentidadTrabajador.Clasificar(_dni);
        if (!documento.EsValido)
            return documento.Error;

        // Solo con lo que la lista ya enseña: un documento que no está en ella no se delata aquí.
        var repetido = Trabajadores.FirstOrDefault(t => t.TrabajadorId != Trabajador?.TrabajadorId
            && t.EmpresaContratistaId.ToString() == _empresaId && t.Dni is { } dni && Normalizado(dni) == documento.Normalizado);
        return repetido is null ? null : Textos["YaDadoDeAlta", $"{repetido.Nombre} {repetido.Apellidos}"].Value;
    }

    private bool Validar()
    {
        _errores = [];
        if (EsAlta && _empresaId.Length == 0)
            _errores[CampoEmpresa] = Textos["ErrorEmpresa"];
        if (PideContratoDelAlta && _contratoDelAlta.Length == 0)
            _errores[CampoContrato] = Textos["ErrorContratoDelAlta"];
        if (string.IsNullOrWhiteSpace(_nombre))
            _errores[CampoNombre] = Textos["ErrorNombre"];
        if (string.IsNullOrWhiteSpace(_apellidos))
            _errores[CampoApellidos] = Textos["ErrorApellidos"];
        if (ErrorDelDocumento() is { } error)
            _errores[CampoDni] = error;
        return _errores.Count == 0;
    }

    private string? MotivoSinGuardar =>
        _sinRespuesta ? Textos["RecargaAntesDeGuardar"].Value
        : EsAlta && _empresas.Count == 0 ? Textos["SinEmpresasTitulo"].Value
        : null;

    private async Task GuardarAsync()
    {
        if (!Visible || _guardando || _sinRespuesta || !(EsAlta || PuedeCorregir))
            return;
        _mensajeError = null;
        _pideRecargar = false;
        if (!Validar())
            return;

        _guardando = true;
        try
        {
            await GuardandoChanged.InvokeAsync(true);
            var destinos = _destinos.Order().ToList();
            var puesto = string.IsNullOrWhiteSpace(_puesto) ? null : _puesto;
            var resultado = Trabajador is { Correccion: { } correccion } corregido
                ? await Mediator.Send(new CorregirTrabajadorContratistaCommand(
                    correccion.ContratoAccesoId, corregido.TrabajadorId, correccion.Version, _nombre, _apellidos, _dni, puesto, destinos))
                : await Mediator.Send(new DarDeAltaTrabajadorContratistaCommand(
                    destinos.Count > 0 ? destinos[0] : ContratoDelAltaSinAsignar(), _nombre, _apellidos, _dni, puesto,
                    Enum.Parse<TipoContratacion>(_tipoContratacion), destinos));

            if (resultado.EsFallido)
            {
                _mensajeError = resultado.Error == EscrituraTrabajadorContratistaErrores.CentroDeBaja
                    ? Textos["ErrorCentroDeBaja"].Value : resultado.Error.Mensaje;
                _pideRecargar = resultado.Error == EscrituraTrabajadorContratistaErrores.Conflicto
                    || resultado.Error == EscrituraTrabajadorContratistaErrores.NoEncontrada
                    || resultado.Error == EscrituraTrabajadorContratistaErrores.CentroDeBaja;
                return;
            }

            Toasts.Mostrar(TextoGuardado(resultado.Valor, destinos.Count), TonoToast.Exito);
            await CerrarYRecargarAsync();
        }
        catch (ValidationException ex)
        {
            _errores = ex.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.First().ErrorMessage);
            // Un error de un dato sin campo propio (los contratos) se dice arriba, para que no se pierda.
            _mensajeError = ex.Errors.FirstOrDefault(e => e.PropertyName is not (CampoNombre or CampoApellidos or CampoDni or CampoPuesto))?.ErrorMessage;
        }
        catch (Exception)
        {
            // La respuesta se pudo perder con el cambio ya guardado.
            _mensajeError = Textos["ErrorGuardar"];
            _pideRecargar = true;
            _sinRespuesta = true;
            // Se cerró mientras tardaba: nadie verá el aviso, así que la lista se lee otra vez.
            if (!_abierto)
                await AlCambiar.InvokeAsync();
        }
        finally
        {
            _guardando = false;
            await GuardandoChanged.InvokeAsync(false);
        }
    }

    private Guid ContratoDelAltaSinAsignar() => PideContratoDelAlta ? Guid.Parse(_contratoDelAlta) : _contratos.Single().ContratoId;

    private string TextoGuardado(ResultadoEscrituraTrabajadorContratista resultado, int elegidos)
    {
        var nombre = $"{_nombre.Trim()} {_apellidos.Trim()}";
        var texto = resultado.SinCambios ? Textos["SinCambios", nombre].Value
            : !EsAlta ? Textos["Guardado", nombre].Value
            : Textos[elegidos == 0 ? "DadoDeAltaSinAsignar" : "DadoDeAlta", nombre].Value;
        if (resultado.ContratosPorConfirmar.Count == 0)
            return texto;

        var centros = _contratos.Where(c => resultado.ContratosPorConfirmar.Contains(c.ContratoId)).Select(c => c.Centro).Distinct();
        return $"{texto} {Textos["SiguenPorConfirmar", string.Join(", ", centros)]}";
    }

    // «Recargar lista» cierra la ficha: pregunta antes de descartar lo escrito, igual que «Cancelar».
    private Task RecargarAsync() => _formulario!.SolicitarCierreAsync();

    // Cerrar, por donde sea, una ficha que pedía recargar o quedó sin respuesta lee la lista otra vez.
    private async Task CambiarVisibleAsync(bool visible)
    {
        if (!visible && _pideRecargar)
            await CerrarYRecargarAsync();
        else
            await VisibleChanged.InvokeAsync(visible);
    }

    private async Task CerrarYRecargarAsync()
    {
        await VisibleChanged.InvokeAsync(false);
        await AlCambiar.InvokeAsync();
    }
}