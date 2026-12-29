using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class InvitarAlAltaTecCommandTests
{
    private const string Destinatario = "contacto@example.org";
    private const string Incierto = "InvitacionAltaTec.ResultadoIncierto";
    private readonly RelojFijo _reloj = new();
    private readonly ContratoAccesoRepositorioFalso _contratos = new();
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        new DateOnly(2026, 3, 1),
        null,
        null);
    private AlcanceMemoizadoRevocableFalso _cartera = new(new AlcanceDatosServiceFalso());
    private readonly VincularTenantContratistaCommandTests.BloqueoEmpresaFalso _bloqueo = new();
    private readonly InvitacionesFalsas _invitaciones = new();
    private PuedeConsultarInvitacionesAltaTec _puedeConsultarInvitaciones = () => true;
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly TransaccionFalsa _transaccion = new();
    private readonly CorreoFalso _correo = new();
    private readonly Consultas _consultas = new();
    private readonly RegistroDeAvisos<InvitarAlAltaTecCommandHandler> _registro = new();

    public InvitarAlAltaTecCommandTests()
    {
        _contrato.EstablecerContacto("Contacto", Destinatario);
        _contratos.Agregar(_contrato);
        _consultas.AlCotejar = () => _transaccion.Dentro.Should().BeFalse();
        _unidad.AlGuardar = () => RenovarVersion(_invitaciones.Fila!);
    }

    // Simula la renovación de Version que hace el interceptor de concurrencia al guardar.
    private static void RenovarVersion(InvitacionAltaTecInbound fila) =>
        typeof(InvitacionAltaTecInbound).GetProperty(nameof(InvitacionAltaTecInbound.Version))!.SetValue(fila, Guid.NewGuid());

    private InvitarAlAltaTecCommandHandler Comando() => new(
        _contratos,
        _cartera,
        new AutorizacionInboundQuePermite(),
        _cartera,
        _bloqueo,
        _puedeConsultarInvitaciones,
        _invitaciones,
        _unidad,
        _transaccion,
        _consultas,
        _correo,
        _reloj,
        _registro);

    private Task<Result> InvitarAsync(Guid? reintento = null) =>
        Comando().Handle(new(_contrato.Id, _contrato.Version, reintento), CancellationToken.None);

    private Task<EstadoInvitacionAltaTecDto?> ConsultarAsync()
    {
        var consulta = new ObtenerEstadoInvitacionAltaTecQueryHandler(
            _contratos,
            _cartera,
            new AutorizacionInboundQuePermite(),
            _puedeConsultarInvitaciones,
            _invitaciones,
            _correo,
            _consultas);
        return consulta.Handle(new(_contrato.Id), CancellationToken.None);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Con_sesion_privilegiada_seleccionada_incluso_caducada_no_se_lee_envia_ni_reintenta(
        bool caducada, bool reintento)
    {
        var seleccion = new SeleccionPrivilegiada(caducada, _contrato.TenantId);
        var servicios = new ServiceCollection();
        servicios.AddApplication();
        servicios.AddSingleton<ICoordenadaSesionPrivilegiada>(seleccion);
        servicios.AddSingleton<ISesionPrivilegiadaActual>(seleccion);
        using var proveedor = servicios.BuildServiceProvider();
        using var ambito = proveedor.CreateScope();
        _puedeConsultarInvitaciones = ambito.ServiceProvider.GetRequiredService<PuedeConsultarInvitacionesAltaTec>();
        if (reintento)
        {
            var ahora = _reloj.GetUtcNow().UtcDateTime;
            var fallida = InvitacionAltaTecInbound.Solicitar(_contrato.Id, ahora);
            fallida.ReservarEnvio(ahora);
            fallida.ConfirmarFalloSinEnvio();
            _invitaciones.Agregar(fallida);
        }

        (await ConsultarAsync()).Should().BeNull();
        _invitaciones.Lecturas.Should().Be(0);
        (await InvitarAsync(_invitaciones.Fila?.Version)).Error.Codigo.Should().Be("InvitacionAltaTec.NoDisponible");
        _invitaciones.Lecturas.Should().Be(0);
        _consultas.Cotejos.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
        _correo.Destinatarios.Should().BeEmpty();

        seleccion.HaySeleccionada = false;
        (await ConsultarAsync())!.PuedeEnviar.Should().BeTrue();
        _invitaciones.Lecturas.Should().Be(1);
    }

    [Fact]
    public async Task Solo_el_contacto_guardado_recibe_un_correo_tras_confirmar_la_reserva_y_fuera_de_la_transaccion()
    {
        _correo.AlEnviar = () =>
        {
            _transaccion.Dentro.Should().BeFalse();
            _unidad.VecesGuardado.Should().Be(2);
            _invitaciones.Fila!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
            return Result.Exito();
        };

        (await ConsultarAsync())!.PuedeEnviar.Should().BeTrue();
        _consultas.Cotejos.Should().BeEmpty();
        (await InvitarAsync()).EsExitoso.Should().BeTrue();
        _consultas.Cotejos.Should().Equal("B10380194");
        (await InvitarAsync()).EsExitoso.Should().BeTrue();
        _correo.Destinatarios.Should().Equal(Destinatario);
        var fila = _invitaciones.Fila!;
        fila.ContratoAccesoId.Should().Be(_contrato.Id);
        fila.Intentos.Should().Be(1);
        fila.SolicitadaEnUtc.Should().Be(_reloj.GetUtcNow().UtcDateTime);
        fila.UltimoIntentoEnUtc.Should().Be(fila.SolicitadaEnUtc);
        fila.EnviadaEnUtc.Should().Be(fila.SolicitadaEnUtc);
        var estado = await ConsultarAsync();
        estado!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Enviada);
        estado.Version.Should().Be(fila.Version);
        estado.PuedeEnviar.Should().BeFalse();
        typeof(EstadoInvitacionAltaTecDto).GetProperties().Should().NotContain(p => p.PropertyType == typeof(string));
        typeof(InvitarAlAltaTecCommand).GetProperties().Should().NotContain(p => p.PropertyType == typeof(string));
    }

    [Theory]
    [InlineData("coincidencia")]
    [InlineData("límite")]
    [InlineData("denegación")]
    [InlineData("error")]
    public async Task Solo_el_cotejo_admitido_sin_coincidencia_permite_solicitar(string caso)
    {
        _consultas.Respuesta = caso switch
        {
            "coincidencia" => Result.Exito(new CotejoCifEmpresaContratistaDto(new CoincidenciaCifDto("Empresa", _consultas.Cif))),
            "límite" => Result.Fallo<CotejoCifEmpresaContratistaDto>(CotejoCifErrores.LimiteSuperado),
            "denegación" => Result.Fallo<CotejoCifEmpresaContratistaDto>(AutorizacionInboundErrores.SinCapacidad),
            _ => Result.Fallo<CotejoCifEmpresaContratistaDto>(Error.Crear("Cotejo.Error", "Error de prueba."))
        };

        (await InvitarAsync()).EsFallido.Should().BeTrue();
        _consultas.Cotejos.Should().Equal(_consultas.Cif);
        SinSolicitud();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_contacto_la_consulta_distingue_si_la_invitacion_esta_habilitada(bool habilitada)
    {
        _correo.Habilitado = habilitada;
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.ContactoCorreo))!.SetValue(_contrato, null);

        var estado = await ConsultarAsync();

        estado!.Estado.Should().BeNull();
        estado.Habilitada.Should().Be(habilitada);
        estado.SinContacto.Should().BeTrue();
        estado.PuedeEnviar.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("B10380195")]
    public async Task Sin_identificacion_fiscal_valida_la_consulta_no_ofrece_el_envio(string cif)
    {
        _consultas.Cif = cif;

        var estado = await ConsultarAsync();

        estado!.PuedeEnviar.Should().BeFalse();
        estado.Motivo.Should().Be(MotivoSinInvitacionAltaTec.SinIdentificacionFiscal);
        estado.SinContacto.Should().BeFalse();
        estado.Habilitada.Should().BeTrue();
        _consultas.Cotejos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("deshabilitada")]
    [InlineData("transacción exterior o cambios pendientes")]
    [InlineData("CIF inválido")]
    [InlineData("cerrado")]
    [InlineData("vinculado")]
    [InlineData("sin contacto")]
    [InlineData("Empresa contratista retirada")]
    public async Task Si_falta_una_condicion_no_coteja_ni_escribe_ni_envia(string caso)
    {
        switch (caso)
        {
            case "deshabilitada":
                _correo.Habilitado = false;
                (await ConsultarAsync())!.PuedeEnviar.Should().BeFalse();
                break;
            case "transacción exterior o cambios pendientes":
                _invitaciones.PuedeIniciar = false;
                break;
            case "CIF inválido":
                _consultas.Cif = "B10380195";
                break;
            case "cerrado":
                _contrato.Finalizar(_contrato.FechaInicio);
                break;
            case "vinculado":
                _contrato.VincularTenantContratista(Guid.NewGuid());
                break;
            case "Empresa contratista retirada":
                RetirarLaPrimera();
                var estado = await ConsultarAsync();
                estado!.PuedeEnviar.Should().BeFalse();
                estado.Motivo.Should().Be(MotivoSinInvitacionAltaTec.EmpresaFuera);
                break;
            case "sin contacto":
                typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.ContactoCorreo))!.SetValue(_contrato, null);
                break;
        }

        (await InvitarAsync()).EsFallido.Should().BeTrue();
        _consultas.Cotejos.Should().BeEmpty();
        SinSolicitud();
    }

    // El contacto del contrato es de la primera Empresa contratista; el contrato sigue abierto con otra.
    private void RetirarLaPrimera()
    {
        var hoy = DiaDeNegocio.Hoy(_reloj);
        _contrato.AnadirParticipacion(Guid.NewGuid(), _contrato.FechaInicio);
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, hoy, Guid.NewGuid(), _reloj.GetUtcNow().UtcDateTime);
    }

    private void SinSolicitud()
    {
        _invitaciones.Fila.Should().BeNull();
        _unidad.VecesGuardado.Should().Be(0);
        _correo.Destinatarios.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_visibilidad_de_gestion_el_contrato_es_indistinguible_de_uno_inexistente(bool portal)
    {
        if (portal)
            _cartera = new(new AlcanceDatosServiceFalso(ladoDeGestion: false));
        else
            _cartera.Revocar();
        var ajeno = await InvitarAsync();
        var inexistente = await Comando().Handle(new(Guid.NewGuid(), _contrato.Version), CancellationToken.None);

        ajeno.Error.Should().Be(portal ? AutorizacionInboundErrores.SinCapacidad : VinculoTenantContratistaErrores.NoEncontrado);
        inexistente.Error.Should().Be(ajeno.Error);
        (await ConsultarAsync()).Should().BeNull();
        _consultas.Cotejos.Should().BeEmpty();
        SinSolicitud();
    }

    [Theory]
    [InlineData("cartera")]
    [InlineData("contacto")]
    [InlineData("CIF")]
    [InlineData("versión")]
    public async Task Revalida_tras_esperar_los_dos_bloqueos_antes_de_reservar(string cambio)
    {
        _bloqueo.AlTomarElBloqueo = () =>
        {
            if (_bloqueo.Empresas.Count == 2)
                _contratos.CierreMientrasEspera = contrato =>
                {
                    switch (cambio)
                    {
                        case "cartera":
                            _cartera.Revocar();
                            break;
                        case "contacto":
                            contrato.EstablecerContacto("Otro", "otro@example.org");
                            break;
                        case "CIF":
                            _consultas.Cif = "B10380392";
                            break;
                        case "versión":
                            typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(contrato, Guid.NewGuid());
                            break;
                    }
                };
        };

        (await InvitarAsync()).EsFallido.Should().BeTrue();
        _contratos.Bloqueados.Should().Equal(_contrato.Id, _contrato.Id);
        _invitaciones.Fila!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Pendiente);
        _unidad.VecesGuardado.Should().Be(1);
        _correo.Destinatarios.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelar_la_peticion_tras_la_reserva_o_la_aceptacion_conserva_el_envio_sin_duplicarlo(bool trasReserva)
    {
        using var peticion = new CancellationTokenSource();
        if (trasReserva)
            _transaccion.AlConfirmarReserva = peticion.Cancel;
        else
            _correo.AlAceptar = peticion.Cancel;

        var resultado = await Comando().Handle(new(_contrato.Id, _contrato.Version), peticion.Token);

        peticion.IsCancellationRequested.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        _unidad.TokensDeGuardado.Should().Equal(peticion.Token, peticion.Token, CancellationToken.None);
        _invitaciones.Fila!.EnviadaEnUtc.Should().Be(_reloj.GetUtcNow().UtcDateTime);
        var estado = await ConsultarAsync();
        estado!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Enviada);
        estado.PuedeEnviar.Should().BeFalse();
        (await InvitarAsync()).EsExitoso.Should().BeTrue();
        _correo.Destinatarios.Should().Equal(Destinatario);
        _invitaciones.Fila!.Intentos.Should().Be(1);
    }

    [Fact]
    public async Task Una_excepcion_del_transporte_solo_deja_su_tipo_en_el_registro()
    {
        _correo.AlEnviar = () => throw new InvalidOperationException($"Mensaje privado para {Destinatario}");

        (await InvitarAsync()).Error.Codigo.Should().Be(Incierto);

        _registro.Entradas.Should().ContainSingle().Which.Texto.Should()
            .Contain(nameof(InvalidOperationException)).And.NotContain("Mensaje privado").And.NotContain(Destinatario);
    }

    [Fact]
    public async Task Una_solicitud_pendiente_sin_intentos_puede_recuperarse_manualmente()
    {
        var pendiente = InvitacionAltaTecInbound.Solicitar(_contrato.Id, _reloj.GetUtcNow().UtcDateTime);
        _invitaciones.Agregar(pendiente);

        (await ConsultarAsync())!.PuedeEnviar.Should().BeTrue();
        (await InvitarAsync()).EsExitoso.Should().BeTrue();

        _consultas.Cotejos.Should().Equal(_consultas.Cif);
        _invitaciones.Fila.Should().BeSameAs(pendiente);
        pendiente.Intentos.Should().Be(1);
        pendiente.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Enviada);
        _correo.Destinatarios.Should().Equal(Destinatario);
    }

    [Theory]
    [InlineData("Email.EnvioCerrado")]
    [InlineData("Email.NoConfigurado")]
    [InlineData("Email.ErrorApi")]
    [InlineData(FalloCorreoSinEnvio.SinConexion)]
    public async Task Solo_un_reintento_expreso_con_la_version_fallida_vuelve_a_enviar(string codigo)
    {
        _correo.AlEnviar = () => Result.Fallo(Error.Crear(codigo, "Rechazo seguro."));
        (await InvitarAsync()).EsFallido.Should().BeTrue();
        var estado = await ConsultarAsync();
        estado!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Fallida);
        estado.PuedeEnviar.Should().BeTrue();
        estado.Motivo.Should().BeNull();
        estado.Version.Should().NotBeNull();

        _correo.AlEnviar = () => Result.Exito();
        (await InvitarAsync()).EsFallido.Should().BeTrue();
        (await InvitarAsync(Guid.NewGuid())).EsFallido.Should().BeTrue();
        _correo.Destinatarios.Should().ContainSingle();
        (await InvitarAsync(estado.Version)).EsExitoso.Should().BeTrue();
        _invitaciones.Fila!.Intentos.Should().Be(2);
        _consultas.Cotejos.Should().Equal(_consultas.Cif, _consultas.Cif);
        _correo.Destinatarios.Should().Equal(Destinatario, Destinatario);
    }

    [Theory]
    [InlineData("confirmación incierta", 0)]
    [InlineData("delegado repetido", 0)]
    [InlineData("caída tras SMTP", 1)]
    [InlineData("versión cambiada tras SMTP", 1)]
    [InlineData("excepción", 1)]
    [InlineData("cancelación", 1)]
    [InlineData("Email.ErrorRed", 1)]
    [InlineData("Email.Desconocido", 1)]
    public async Task La_duda_bloquea_incluso_el_reintento_expreso(string caso, int envios)
    {
        _transaccion.Incidencia = caso;
        _correo.AlEnviar = () => caso switch
        {
            "excepción" => throw new InvalidOperationException(),
            "cancelación" => throw new OperationCanceledException(),
            "caída tras SMTP" => Result.Exito(),
            "versión cambiada tras SMTP" => CambiarVersionTrasElEnvio(),
            _ => Result.Fallo(Error.Crear(caso, "Resultado desconocido."))
        };

        var resultado = await InvitarAsync();
        resultado.Error.Codigo.Should().Be(Incierto);
        var estado = await ConsultarAsync();
        estado!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
        estado.PuedeEnviar.Should().BeFalse();
        _transaccion.Incidencia = null;
        _correo.AlEnviar = () => Result.Exito();
        (await InvitarAsync()).EsFallido.Should().BeTrue();
        (await InvitarAsync(estado.Version)).EsFallido.Should().BeTrue();
        _correo.Destinatarios.Should().HaveCount(envios);
        _invitaciones.Fila!.Intentos.Should().Be(1);

        Result CambiarVersionTrasElEnvio()
        {
            RenovarVersion(_invitaciones.Fila!);
            return Result.Exito();
        }
    }

    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    }

    internal sealed class CorreoFalso : ICorreoInvitacionAltaTec
    {
        public bool Habilitado { get; set; } = true;
        public List<string> Destinatarios { get; } = [];
        public Func<Result> AlEnviar { get; set; } = () => Result.Exito();
        public Action? AlAceptar { get; set; }

        public Task<Result> EnviarAsync(string destinatario, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Destinatarios.Add(destinatario);
            var resultado = AlEnviar();
            if (resultado.EsExitoso)
                AlAceptar?.Invoke();
            return Task.FromResult(resultado);
        }
    }

    private sealed class SeleccionPrivilegiada(bool caducada, Guid tenantId)
        : ICoordenadaSesionPrivilegiada, ISesionPrivilegiadaActual
    {
        private readonly SesionPrivilegiadaActiva? _sesion = caducada ? null
            : new(Guid.NewGuid(), Guid.NewGuid(), tenantId, CapacidadPrivilegio.SoporteLectura, null);

        public bool HaySeleccionada { get; set; } = true;
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(HaySeleccionada ? _sesion : null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }

    internal sealed class InvitacionesFalsas : IInvitacionAltaTecRepository
    {
        public bool PuedeIniciar { get; set; } = true;
        public int Lecturas { get; private set; }
        public InvitacionAltaTecInbound? Fila { get; private set; }

        public Task<InvitacionAltaTecInbound?> ObtenerAsync(Guid contratoAccesoId, CancellationToken cancellationToken)
        {
            Lecturas++;
            return Task.FromResult(Fila?.ContratoAccesoId == contratoAccesoId ? Fila : null);
        }

        public void Agregar(InvitacionAltaTecInbound invitacion) => Fila = invitacion;
    }

    private sealed class TransaccionFalsa : ITransaccionDeComando
    {
        private int _numero;
        public string? Incidencia { get; set; }
        public Action? AlConfirmarReserva { get; set; }
        public bool Dentro { get; private set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Dentro = true;
            try
            {
                _numero++;
                if (_numero == 3 && Incidencia == "caída tras SMTP")
                    throw new InvalidOperationException();
                var resultado = await operacion(cancellationToken);
                if (_numero == 2 && Incidencia == "confirmación incierta")
                    throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
                // La reserva quedó en la base. El segundo intento solo la ve, nunca la ganó.
                if (_numero == 2 && Incidencia == "delegado repetido")
                    return await operacion(cancellationToken);
                if (_numero == 2 && resultado.EsExitoso)
                    AlConfirmarReserva?.Invoke();
                return resultado;
            }
            finally
            {
                Dentro = false;
            }
        }
    }

    private sealed class Consultas : ISender
    {
        public string Cif { get; set; } = "B10380194";
        public Result<CotejoCifEmpresaContratistaDto> Respuesta { get; set; } = Result.Exito(CotejoCifEmpresaContratistaDto.SinCoincidencia);
        public List<string> Cotejos { get; } = [];
        public Action? AlCotejar { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerDatosDeFilasContratoAccesoQuery filas)
            {
                // «Sin CIF» llega de la lectura como null, no como cadena vacía.
                DatosFilaContratoAccesoDto[] datos = [new(filas.ContratoIds.Single(), null, Cif.Length == 0 ? null : Cif, null, null)];
                return Task.FromResult((TResponse)(object)datos);
            }
            if (request is CotejarCifEmpresaContratistaQuery cotejo)
            {
                AlCotejar?.Invoke();
                Cotejos.Add(cotejo.Cif);
                return Task.FromResult((TResponse)(object)Respuesta);
            }
            throw new NotSupportedException(request.GetType().Name);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
