using CaeManager.Application.Inbound.Comercial.Commands.ContratarLineaInbound;
using CaeManager.Application.Inbound.Comercial.Commands.CorregirLineaInbound;
using CaeManager.Application.Inbound.Comercial.Commands.DarDeBajaLineaInbound;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerTenantObjetivoSesion;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Plataforma.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Plataforma.Pages;

/// <summary>
/// Tarjeta 31, «Alta del Tenant TCE», del Actor de Plataforma TALVEG. Contrata la línea Inbound del Producto Contratado
/// (B-04a, <see cref="ContratarLineaInboundCommand"/>) sobre el Tenant activo de la Sesión Privilegiada de Aprovisionamiento,
/// que es el Tenant beneficiario, y la corrige o la da de baja (#2256). El Tenant se crea antes por la vía vigente (D-A); el
/// Administrador y la Asignación de Operación Inbound van a B-04b (D-D) y aquí son shortcut.
///
/// <para>
/// <b>Autorización</b>: la pantalla lee la identidad de plataforma (<see cref="ObtenerIdentidadPlataformaQuery"/>) y el
/// Tenant activo (<see cref="ObtenerTenantObjetivoSesionQuery"/>) para no ofrecer acciones que el comando va a denegar, igual
/// que <c>Plataforma.razor</c> con el Encargo de administración. Eso no autoriza nada: la autoridad es
/// <c>AutoridadSobreLaLineaInbound</c> en cada comando, y ningún comando recibe un Tenant: actúan sobre el Tenant activo.
/// Con impersonación no se ofrece nada: el Actor real no actúa como el Usuario simulado.
/// </para>
/// </summary>
public partial class AltaTenantTce
{
    internal enum AccesoPantalla { SinSesion, Impersonacion, TenantNoResuelto, Permitida }

    private sealed record FilaResumen(string Clave, string Valor);

    private sealed record SeccionResumen(int Paso, string Titulo, IReadOnlyList<FilaResumen> Filas);

    private sealed record LineaContratada(Guid Id, string Pagador, TramoTrabajadoresActivos Tramo, ModalidadSuscripcionAlta Modalidad);

    private static readonly string[] ClavesPasos = ["tenant", "operacion", "producto", "administrador", "resumen"];

    [Inject] private IMediator Mediator { get; set; } = default!;

    private bool _cargando = true;
    private bool _errorCarga;
    private IdentidadPlataformaDto? _identidad;
    private ClienteAutorizadoDto? _tenant;

    private int _paso = 1;
    private bool _cancelado;
    private bool _enviando;
    private string? _error;
    private LineaContratada? _contratado;
    private string _pagador = string.Empty;
    private TramoTrabajadoresActivos? _tramo;
    private ModalidadSuscripcionAlta? _modalidad;

    // Opción A' (DECISION_LOG e496f33): la declaración «solo Inbound» es opcional y la marca el Actor de Plataforma TALVEG;
    // nunca viene marcada, ni en el alta ni en la corrección (la corrección no la copia de la fila sustituida).
    private bool _declaraSoloInbound;
    // null = sin elegir: la corrección exige elegir la declaración «solo Inbound», sin valor por defecto.
    private bool? _declaraSoloInboundCorr;

    private bool _editandoLinea;
    // La línea que había al abrir la corrección o la baja: el comando solo actúa si sigue siendo la vigente.
    private Guid _lineaDeLaAccion;
    private bool _enviandoLinea;

    // Un solo envío a la vez en toda la pantalla: el alta y la línea comparten el Mediator y el DbContext del circuito.
    private bool Ocupado => _enviando || _enviandoLinea;
    private bool _confirmarBaja;
    private string? _errorLinea;
    private string? _exitoLinea;
    private string _pagadorCorr = string.Empty;
    private TramoTrabajadoresActivos? _tramoCorr;
    private ModalidadSuscripcionAlta? _modalidadCorr;

    /// <summary>
    /// Con Usuario simulado, nada. Sin la capacidad, o si el Tenant activo no se resuelve (no hay Tenant activo o la
    /// política no da acceso a él), tampoco: los tres comandos lo denegarían.
    /// </summary>
    internal AccesoPantalla Acceso => _identidad switch
    {
        { UsuarioSimuladoId: not null } => AccesoPantalla.Impersonacion,
        { CapacidadActiva: CapacidadPrivilegio.Aprovisionamiento } => _tenant is null ? AccesoPantalla.TenantNoResuelto : AccesoPantalla.Permitida,
        _ => AccesoPantalla.SinSesion,
    };

    private string NombreTenant => _tenant?.Nombre ?? string.Empty;

    private string PasoActualClave => ClavesPasos[_paso - 1];

    private string TextoPrimario => _paso < 5 ? Textos["Continuar"] : Textos["DarDeAlta"];

    private string TituloHecho => string.Format(Textos["HechoTitulo"].Value, NombreTenant);

    private string TextoHecho => _contratado is { } c
        ? string.Format(Textos["HechoTexto"].Value, NombreTenant, c.Pagador, TextoTramo(c.Tramo), TextoModalidad(c.Modalidad))
        : string.Empty;

    private string MensajeBaja => string.Format(Textos["BajaMensaje"].Value, NombreTenant);

    private IReadOnlyList<PasoDefinicion> Pasos =>
    [
        new(ClavesPasos[0], Textos["PasoTenant"]),
        new(ClavesPasos[1], Textos["PasoOperacion"]),
        new(ClavesPasos[2], Textos["PasoProducto"]),
        new(ClavesPasos[3], Textos["PasoAdministrador"]),
        new(ClavesPasos[4], Textos["PasoResumen"]),
    ];

    private IReadOnlySet<string> PasosHechos => ClavesPasos.Take(_paso - 1).ToHashSet();

    private IReadOnlyList<SeccionResumen> SeccionesResumen =>
    [
        new(1, Textos["SeccionTenant"], [new(Textos["CampoTenantTce"], NombreTenant)]),
        new(2, Textos["SeccionOperacion"], [new(Textos["ResumenOperador"], Textos["ResumenNoDisponible"])]),
        new(3, Textos["SeccionProducto"],
        [
            new(Textos["ResumenProducto"], Textos["ResumenProductoInbound"]),
            new(Textos["CampoPagador"], _pagador.Trim()),
            new(Textos["CampoTramo"], _tramo is { } t ? TextoTramo(t) : string.Empty),
            new(Textos["CampoModalidad"], _modalidad is { } m ? TextoModalidad(m) : string.Empty),
            new(Textos["CampoBeneficiario"], NombreTenant),
            new(Textos["CampoVigencia"], Textos["CampoVigenciaValor"]),
        ]),
        new(4, Textos["SeccionAdministrador"], [new(Textos["ResumenAdministrador"], Textos["ResumenNoDisponible"])]),
    ];

    protected override Task OnInitializedAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        try
        {
            _identidad = await Mediator.Send(new ObtenerIdentidadPlataformaQuery());
            _tenant = _identidad is { UsuarioSimuladoId: null, CapacidadActiva: CapacidadPrivilegio.Aprovisionamiento }
                ? await Mediator.Send(new ObtenerTenantObjetivoSesionQuery())
                : null;
        }
        catch
        {
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private void CambiarPagador(string valor) { _pagador = valor; _error = null; }

    private void CambiarTramo(TramoTrabajadoresActivos? valor) { _tramo = valor; _error = null; }

    private void CambiarModalidad(ModalidadSuscripcionAlta? valor) { _modalidad = valor; _error = null; }

    private void CambiarDeclaracionSoloInbound(ChangeEventArgs e) { _declaraSoloInbound = e.Value is true; _error = null; }

    private const string IdErrorDeclaracion = "alta-tce-corr-declaracion-error";

    // El error de la línea es uno solo; solo es de la declaración cuando es el mensaje de «sin elegir».
    private bool ErrorEsDeDeclaracion => _errorLinea is not null && _errorLinea == Textos["ErrorDeclaracionCorreccion"].Value;

    private void ElegirDeclaracionSoloInboundCorr(bool declara) { _declaraSoloInboundCorr = declara; _errorLinea = null; }

    private void CambiarPagadorCorr(string valor) { _pagadorCorr = valor; _errorLinea = null; }

    private void CambiarTramoCorr(TramoTrabajadoresActivos? valor) { _tramoCorr = valor; _errorLinea = null; }

    private void CambiarModalidadCorr(ModalidadSuscripcionAlta? valor) { _modalidadCorr = valor; _errorLinea = null; }

    /// <summary>Lo que falta para poder mandar la línea, o null. Lo repite el validador de cada comando.</summary>
    private string? FaltaEnLinea(string pagador, TramoTrabajadoresActivos? tramo, ModalidadSuscripcionAlta? modalidad)
    {
        if (!ProductoContratado.EsPagadorStripeCustomerIdValido(pagador.Trim()))
            return Textos["ErrorPagador"].Value;
        if (tramo is null || modalidad is null)
            return Textos["ErrorTramoModalidad"].Value;
        return null;
    }

    private Task AvanzarAsync()
    {
        if (_paso == 5)
            return DarDeAltaAsync();

        if (_paso == 3 && FaltaEnLinea(_pagador, _tramo, _modalidad) is { } falta)
        {
            _error = falta;
            return Task.CompletedTask;
        }

        _error = null;
        _cancelado = false;
        _paso++;
        return Task.CompletedTask;
    }

    private void Atras()
    {
        _error = null;
        _paso = Math.Max(1, _paso - 1);
    }

    private void IrA(int paso)
    {
        if (Ocupado)
            return;
        _error = null;
        _paso = paso;
    }

    private void Cancelar()
    {
        _paso = 1;
        _pagador = string.Empty;
        _tramo = null;
        _modalidad = null;
        _declaraSoloInbound = false;
        _error = null;
        _cancelado = true;
    }

    private async Task DarDeAltaAsync()
    {
        if (Ocupado)
            return;
        if (FaltaEnLinea(_pagador, _tramo, _modalidad) is { } falta || _tramo is not { } tramo || _modalidad is not { } modalidad)
        {
            _paso = 3;
            _error = FaltaEnLinea(_pagador, _tramo, _modalidad);
            return;
        }

        // Lo enviado se fija antes de mandar: la confirmación cuenta esto, no lo que haya en los campos después.
        var pagador = _pagador.Trim();
        _enviando = true;
        _error = null;
        try
        {
            var resultado = await Mediator.Send(new ContratarLineaInboundCommand(
                pagador, tramo, modalidad, DeclaraSoloInbound: _declaraSoloInbound));
            if (resultado.EsExitoso)
            {
                _contratado = new LineaContratada(resultado.Valor, pagador, tramo, modalidad);
                // Un aviso anterior de la línea (la baja hecha) ya no describe lo vigente.
                _errorLinea = null;
                _exitoLinea = null;
            }
            else
            {
                var texto = TextoError(resultado.Error.Codigo, "ErrorNoAutorizadoContratar");
                _error = resultado.Error.Codigo == ErroresContratarLineaInbound.YaContratada.Codigo
                    ? $"{texto} {Textos["YaContratadaPista"]}"
                    : texto;
            }
        }
        catch
        {
            _error = Textos["ErrorInesperado"];
        }
        finally
        {
            _enviando = false;
        }
    }

    private async Task<bool> LeerLineaDeLaAccionAsync(string claveNoAutorizado)
    {
        _errorLinea = null;
        _exitoLinea = null;
        _enviandoLinea = true;
        try
        {
            var lectura = await Mediator.Send(new LineaInboundVigenteIdQuery());
            if (lectura.EsExitoso)
            {
                if (_contratado is { } resumen && resumen.Id != lectura.Valor)
                {
                    InvalidarResumenSiCambio(ErroresDarDeBajaLineaInbound.LineaCambiada.Codigo);
                    _errorLinea = Textos["ErrorLineaCambiada"];
                    return false;
                }
                _lineaDeLaAccion = lectura.Valor;
                return true;
            }

            InvalidarResumenSiCambio(lectura.Error.Codigo);
            _errorLinea = TextoError(lectura.Error.Codigo, claveNoAutorizado);
        }
        catch
        {
            _errorLinea = Textos["ErrorLecturaLinea"];
        }
        finally
        {
            _enviandoLinea = false;
        }

        return false;
    }

    private void InvalidarResumenSiCambio(string codigo)
    {
        if (_contratado is null || (codigo != ErroresDarDeBajaLineaInbound.LineaCambiada.Codigo
            && codigo != ErroresDarDeBajaLineaInbound.SinLineaVigente.Codigo)) return;

        _contratado = null;
        _paso = 1;
        _declaraSoloInbound = false;
        _editandoLinea = false;
    }

    private async Task EmpezarEdicion()
    {
        if (Ocupado || !await LeerLineaDeLaAccionAsync("ErrorNoAutorizadoCorregir"))
            return;

        _pagadorCorr = string.Empty;
        _tramoCorr = null;
        _modalidadCorr = null;
        _declaraSoloInboundCorr = null;
        _editandoLinea = true;
    }

    private void CancelarEdicion()
    {
        _errorLinea = null;
        _editandoLinea = false;
    }

    private async Task PedirBaja()
    {
        if (Ocupado || !await LeerLineaDeLaAccionAsync("ErrorNoAutorizadoBaja"))
            return;

        _confirmarBaja = true;
    }

    private async Task GuardarCorreccionAsync()
    {
        if (Ocupado)
            return;
        if (FaltaEnLinea(_pagadorCorr, _tramoCorr, _modalidadCorr) is { } falta || _tramoCorr is not { } tramo || _modalidadCorr is not { } modalidad)
        {
            _errorLinea = FaltaEnLinea(_pagadorCorr, _tramoCorr, _modalidadCorr);
            return;
        }

        if (_declaraSoloInboundCorr is not { } declaraSoloInbound)
        {
            _errorLinea = Textos["ErrorDeclaracionCorreccion"];
            return;
        }

        _enviandoLinea = true;
        _errorLinea = null;
        try
        {
            var pagador = _pagadorCorr.Trim();
            var resultado = await Mediator.Send(new CorregirLineaInboundCommand(
                _lineaDeLaAccion, pagador, tramo, modalidad, DeclaraSoloInbound: declaraSoloInbound));
            if (resultado.EsExitoso)
            {
                _editandoLinea = false;
                _exitoLinea = Textos["CorreccionHecha"];
                // La confirmación del alta cuenta lo vigente, no lo que se envió al contratar.
                if (_contratado is not null)
                    _contratado = new LineaContratada(resultado.Valor, pagador, tramo, modalidad);
            }
            else
            {
                InvalidarResumenSiCambio(resultado.Error.Codigo);
                _errorLinea = TextoError(resultado.Error.Codigo, "ErrorNoAutorizadoCorregir");
                // El formulario apunta a la línea de antes y ya no puede guardar: se cierra, y al abrirlo se lee la vigente.
                if (resultado.Error.Codigo == ErroresDarDeBajaLineaInbound.LineaCambiada.Codigo)
                    _editandoLinea = false;
            }
        }
        catch
        {
            _errorLinea = Textos["ErrorInesperado"];
        }
        finally
        {
            _enviandoLinea = false;
        }
    }

    private async Task DarDeBajaAsync()
    {
        if (Ocupado)
            return;

        _enviandoLinea = true;
        _errorLinea = null;
        _exitoLinea = null;
        try
        {
            var resultado = await Mediator.Send(new DarDeBajaLineaInboundCommand(_lineaDeLaAccion));
            if (resultado.EsExitoso)
            {
                _exitoLinea = Textos["BajaHecha"];
                // Tras la baja ya no hay Producto Contratado Inbound activo: la confirmación del alta deja de valer.
                _contratado = null;
                _paso = 1;
                // La declaración «solo Inbound» valía para el alta que se acaba de dar de baja; un alta nueva empieza sin marcar.
                _declaraSoloInbound = false;
            }
            else
            {
                InvalidarResumenSiCambio(resultado.Error.Codigo);
                _errorLinea = TextoError(resultado.Error.Codigo, "ErrorNoAutorizadoBaja");
            }
        }
        catch
        {
            _errorLinea = Textos["ErrorInesperado"];
        }
        finally
        {
            _enviandoLinea = false;
            _confirmarBaja = false;
        }
    }

    // Los errores de los comandos vienen del backend, en castellano y con el nombre interno de la línea: la pantalla los
    // traduce por código a sus textos (es-ES y ca-ES, con «Valida»). Un código que no conoce cae en ErrorInesperado.
    private static readonly IReadOnlyDictionary<string, string> ClavesDeError = new Dictionary<string, string>
    {
        [ErroresContratarLineaInbound.TenantNoEncontrado.Codigo] = "ErrorOrganizacionNoEncontrada",
        [ErroresContratarLineaInbound.TenantNoValido.Codigo] = "ErrorOrganizacionNoValida",
        [ErroresContratarLineaInbound.PagadorNoValido.Codigo] = "ErrorPagador",
        [ErroresContratarLineaInbound.ContratoNoValido.Codigo] = "ErrorTramoModalidadNoValidos",
        [ErroresContratarLineaInbound.YaContratada.Codigo] = "ErrorYaContratada",
        [ErroresDarDeBajaLineaInbound.SinLineaVigente.Codigo] = "ErrorSinLineaVigente",
        [ErroresDarDeBajaLineaInbound.VigenciaAunNoIniciada.Codigo] = "ErrorVigenciaAunNoIniciada",
        [ErroresDarDeBajaLineaInbound.LineaCambiada.Codigo] = "ErrorLineaCambiada",
    };

    private string TextoError(string codigo, string claveNoAutorizado) =>
        codigo == ErroresContratarLineaInbound.NoAutorizado.Codigo
            ? Textos[claveNoAutorizado]
            : Textos[ClavesDeError.GetValueOrDefault(codigo, "ErrorInesperado")];
    private string TextoTramo(TramoTrabajadoresActivos tramo) => TextoTramo(Textos, tramo);

    private string TextoModalidad(ModalidadSuscripcionAlta modalidad) => TextoModalidad(Textos, modalidad);

    internal static string TextoTramo(IStringLocalizer<TextosAltaTenantTce> textos, TramoTrabajadoresActivos tramo)
    {
        var (minimo, maximo) = TramosTrabajadoresActivos.Rango(tramo);
        return string.Format(textos["TramoRango"].Value, minimo, maximo);
    }

    internal static string TextoModalidad(IStringLocalizer<TextosAltaTenantTce> textos, ModalidadSuscripcionAlta modalidad) =>
        modalidad == ModalidadSuscripcionAlta.Anual ? textos["ModalidadAnual"] : textos["ModalidadMensual"];
}
