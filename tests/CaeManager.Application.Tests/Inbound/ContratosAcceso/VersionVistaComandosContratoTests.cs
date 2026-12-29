using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CancelarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.BandejaSalida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Estos comandos exigen la versión que el usuario vio en pantalla. La versión vacía la
/// rechaza el handler, con el código contractual <c>ContratoAcceso.VersionRequerida</c> y tras comprobar el alcance: el
/// validador no la rechaza, porque su <c>ValidationException</c> se saltaría ese código y el alcance.
/// </summary>
public class VersionVistaComandosContratoTests
{
    private readonly VigenciasSuspensionFalsas _vigencias = new();
    private static readonly DateOnly Inicio = new(2026, 3, 1);

    [Fact]
    public async Task SuspensionContrato_exige_cartera_centro_version_y_transicion_explicita()
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, null, null);
        var repositorio = new ContratoAccesoRepositorioFalso();
        repositorio.Agregar(contrato);
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.Add(contrato);
        var unidad = new UnitOfWorkFalso();
        var suspender = new CambiarSuspensionContratoAccesoCommand(contrato.Id, AccionSuspensionContrato.Suspender, contrato.Version);
        var reanudar = suspender with { Accion = AccionSuspensionContrato.Reanudar };
        var invalida = suspender with { Accion = default };
        new CambiarSuspensionContratoAccesoCommandValidator().Validate(invalida).IsValid.Should().BeFalse();
        (await Ejecutar(invalida)).EsExitoso.Should().BeFalse();
        (await Ejecutar(reanudar)).EsExitoso.Should().BeFalse();
        (await Ejecutar(suspender, new(ladoDeGestion: false))).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        (await Ejecutar(suspender, new(false, [], centroIdsVisibles: [contrato.CentroId]))).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        (await Ejecutar(suspender, new(false, [contrato.ClienteEmpresarialId], centroIdsVisibles: []))).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        (await Ejecutar(suspender with { Version = Guid.NewGuid() })).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        unidad.VecesGuardado.Should().Be(0);
        (await Ejecutar(suspender)).EsExitoso.Should().BeTrue();
        contrato.VigenteEn(Inicio).Should().BeFalse();
        (await Ejecutar(suspender)).EsExitoso.Should().BeFalse();
        consultas.CentrosDeBaja.Add(contrato.CentroId);
        (await Ejecutar(reanudar)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        unidad.VecesGuardado.Should().Be(1);
        consultas.CentrosDeBaja.Clear();
        (await Ejecutar(reanudar)).EsExitoso.Should().BeTrue();
        contrato.VigenteEn(Inicio).Should().BeTrue();
        (await Ejecutar(suspender)).EsExitoso.Should().BeTrue();
        contrato.Finalizar(Inicio, Inicio);
        (await Ejecutar(reanudar)).EsExitoso.Should().BeFalse();
        contrato.VigenteEn(Inicio).Should().BeFalse();
        unidad.VecesGuardado.Should().Be(3);

        Task<Result> Ejecutar(CambiarSuspensionContratoAccesoCommand orden, AlcanceDatosServiceFalso? cartera = null) =>
            new CambiarSuspensionContratoAccesoCommandHandler(repositorio, consultas, cartera ?? new(), unidad,
                new CurrentUserServiceFalso(Guid.NewGuid()), new AutorizacionInboundQuePermite(), new InvalidadorAlcanceInerte(),
                new TransaccionDeComandoFalsa(), _vigencias, _vigencias, TimeProvider.System)
                .Handle(orden, default);
    }

    public static TheoryData<Type> Comandos => new()
    {
        typeof(ActualizarContratoAccesoCommand),
        typeof(RenovarContratoAccesoCommand),
        typeof(CambiarSuspensionContratoAccesoCommand),
        typeof(CerrarContratoAccesoCommand),
        typeof(FijarCondicionesContratoAccesoCommand),
        typeof(CancelarContratoAccesoCommand),
        typeof(EliminarContratoAccesoCommand),
        typeof(VincularTenantContratistaCommand),
        typeof(InvitarAlAltaTecCommand),
        typeof(VincularComoEnContratoCommand),
        typeof(AnadirParticipacionContratoAccesoCommand),
        typeof(RetirarParticipacionContratoAccesoCommand),
        typeof(AnularParticipacionContratoAccesoCommand),
        typeof(QuitarActividadContratoCommand)
    };

    [Theory]
    [MemberData(nameof(Comandos))]
    public void El_constructor_exige_la_version_vista(Type tipo)
    {
        var version = tipo.GetConstructors().Single().GetParameters().Single(p => p.Name == "Version");
        version.IsOptional.Should().BeFalse();
    }

    [Fact]
    public void Actualizar_exige_elegir_que_hacer_con_las_notas_y_conserva_el_limite_al_fijarlas()
    {
        var notas = typeof(ActualizarContratoAccesoCommand).GetConstructors().Single().GetParameters().Single(p => p.Name == "Notas");
        notas.ParameterType.Should().Be(typeof(CambioNotasContrato));
        notas.HasDefaultValue.Should().BeFalse();

        var validador = new ActualizarContratoAccesoCommandValidator();
        var conservar = new ActualizarContratoAccesoCommand(Guid.NewGuid(), null, CambioNotasContrato.Conservar, Guid.NewGuid());
        validador.Validate(conservar).IsValid.Should().BeTrue();
        var exceso = new string('a', ContratoAcceso.LongitudMaximaNotas + 1);
        validador.Validate(conservar with { Notas = CambioNotasContrato.Fijar(exceso) }).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Actualizar_no_rechaza_la_version_vacia_en_la_validacion_el_codigo_sale_del_handler()
    {
        var validador = new ActualizarContratoAccesoCommandValidator();

        validador.Validate(new ActualizarContratoAccesoCommand(Guid.NewGuid(), null, CambioNotasContrato.Fijar("Nota"), Guid.Empty)).IsValid.Should().BeTrue();
        validador.Validate(new ActualizarContratoAccesoCommand(Guid.Empty, null, CambioNotasContrato.Fijar("Nota"), Guid.NewGuid())).IsValid.Should().BeFalse(
            "el resto de reglas del validador siguen vigentes");
    }

    [Fact]
    public void Renovar_no_rechaza_la_version_vacia_en_la_validacion_el_codigo_sale_del_handler()
    {
        var validador = new RenovarContratoAccesoCommandValidator();
        var fin = DiaDeNegocio.Hoy().AddDays(40);

        validador.Validate(new RenovarContratoAccesoCommand(Guid.NewGuid(), fin, Guid.Empty)).IsValid.Should().BeTrue();
        validador.Validate(new RenovarContratoAccesoCommand(Guid.Empty, fin, Guid.NewGuid())).IsValid.Should().BeFalse(
            "el resto de reglas del validador siguen vigentes");
    }

    [Theory]
    [InlineData("condiciones")]
    [InlineData("cancelar")]
    [InlineData("eliminar")]
    public async Task Sin_version_vista_se_comprueba_la_cartera_y_no_se_modifica_el_contrato(string accion)
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(5), null, null);
        TenantDeEntidad.Fijar(contrato, Guid.NewGuid());
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.Add(contrato);
        var inicial = (contrato.Version, contrato.Estado, contrato.Tipo, contrato.EstaEliminado);
        var repositorio = new ContratoAccesoRepositorioFalso();
        repositorio.Agregar(contrato);
        var unidad = new UnitOfWorkFalso();
        var permiso = new AutorizacionInboundQuePermite();

        var ajeno = await EjecutarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false));
        var propio = await EjecutarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [contrato.ClienteEmpresarialId], centroIdsVisibles: [contrato.CentroId]));

        ajeno.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        propio.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        (contrato.Version, contrato.Estado, contrato.Tipo, contrato.EstaEliminado).Should().Be(inicial);
        unidad.VecesGuardado.Should().Be(0);

        Task<Result> EjecutarAsync(IAlcanceDatosService cartera) => accion switch
        {
            "condiciones" => new FijarCondicionesContratoAccesoCommandHandler(repositorio, cartera, unidad, permiso,
                new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(), consultas,
                new TenantActualFijo(contrato.TenantId), new CurrentUserServiceFalso(Guid.NewGuid()), TimeProvider.System)
                .Handle(new(contrato.Id, new(Tipo: TipoContratoAcceso.Obra), Guid.Empty), CancellationToken.None),
            "cancelar" => new CancelarContratoAccesoCommandHandler(repositorio, new EvidenciasFalsas(), cartera, unidad, TimeProvider.System, permiso)
                .Handle(new(contrato.Id, Guid.Empty), CancellationToken.None),
            "eliminar" => new EliminarContratoAccesoCommandHandler(repositorio, cartera, unidad, new CurrentUserServiceFalso(Guid.NewGuid()), TimeProvider.System, permiso)
                .Handle(new(contrato.Id, Guid.Empty), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(accion))
        };
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Por_el_pipeline_de_MediatR_la_version_vacia_devuelve_VersionRequerida_sin_excepcion_ni_guardado(Type tipo)
    {
        var clienteEmpresarial = Guid.NewGuid();
        var contrato = TenantDeEntidad.Fijar(ContratoAcceso.Crear(clienteEmpresarial, Guid.NewGuid(), Guid.NewGuid(), Inicio, null, "Nota"), Guid.NewGuid());
        var actividad = ActividadContrato.Anadir(contrato.Id, new ActividadCatalogo("actividad-prueba", "Actividad de prueba"), Guid.NewGuid());
        var repositorio = new ContratoAccesoRepositorioFalso();
        repositorio.Agregar(contrato);
        var unitOfWork = new UnitOfWorkFalso();
        await using var proveedor = Pipeline(repositorio, unitOfWork, contrato, actividad);
        var mediador = proveedor.GetRequiredService<ISender>();

        var hoy = DiaDeNegocio.Hoy();
        object comando = tipo.Name switch
        {
            nameof(ActualizarContratoAccesoCommand) => new ActualizarContratoAccesoCommand(contrato.Id, hoy.AddDays(40), CambioNotasContrato.Fijar("Cambiada"), Guid.Empty),
            nameof(RenovarContratoAccesoCommand) => new RenovarContratoAccesoCommand(contrato.Id, hoy.AddDays(40), Guid.Empty),
            nameof(CambiarSuspensionContratoAccesoCommand) => new CambiarSuspensionContratoAccesoCommand(contrato.Id, AccionSuspensionContrato.Suspender, Guid.Empty),
            nameof(CerrarContratoAccesoCommand) => new CerrarContratoAccesoCommand(contrato.Id, hoy, Guid.Empty),
            nameof(FijarCondicionesContratoAccesoCommand) => new FijarCondicionesContratoAccesoCommand(contrato.Id, new(Tipo: TipoContratoAcceso.Obra), Guid.Empty),
            nameof(CancelarContratoAccesoCommand) => new CancelarContratoAccesoCommand(contrato.Id, Guid.Empty),
            nameof(EliminarContratoAccesoCommand) => new EliminarContratoAccesoCommand(contrato.Id, Guid.Empty),
            nameof(VincularTenantContratistaCommand) => new VincularTenantContratistaCommand(contrato.Id, Guid.Empty, "B10380194"),
            nameof(InvitarAlAltaTecCommand) => new InvitarAlAltaTecCommand(contrato.Id, Guid.Empty),
            nameof(VincularComoEnContratoCommand) => new VincularComoEnContratoCommand(contrato.Id, Guid.Empty, "B10380194"),
            nameof(AnadirParticipacionContratoAccesoCommand) => new AnadirParticipacionContratoAccesoCommand(contrato.Id, Guid.NewGuid(), hoy, Guid.Empty),
            nameof(RetirarParticipacionContratoAccesoCommand) => new RetirarParticipacionContratoAccesoCommand(contrato.Id, Guid.NewGuid(), hoy, Guid.Empty),
            nameof(AnularParticipacionContratoAccesoCommand) => new AnularParticipacionContratoAccesoCommand(contrato.Id, Guid.NewGuid(), Guid.Empty),
            nameof(QuitarActividadContratoCommand) => new QuitarActividadContratoCommand(actividad.Id, hoy, "Fin de actividad", Guid.Empty),
            _ => throw new ArgumentOutOfRangeException(nameof(tipo))
        };
        var resultado = (await mediador.Send(comando)).Should().BeAssignableTo<Result>().Which;

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        resultado.Error.Codigo.Should().NotBe(ConcurrenciaOptimista.CodigoConflicto);
        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Nota");
        contrato.HistorialVigencia.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// El registro real de <c>AddApplication</c> (MediatR, validadores y <see cref="ValidationBehavior{TRequest,TResponse}"/>,
    /// el último behavior antes del handler) con las dependencias del handler en fakes. El resto del pipeline pide
    /// Infrastructure y no entra: el único behavior que podría cortar este caso antes del handler es el de validación.
    /// </summary>
    private static ServiceProvider Pipeline(ContratoAccesoRepositorioFalso repositorio, UnitOfWorkFalso unitOfWork,
        ContratoAcceso contrato, ActividadContrato actividad)
    {
        var registrados = new ServiceCollection();
        registrados.AddApplication();

        IServiceCollection servicios = new ServiceCollection();
        foreach (var registro in registrados.Where(d => d.ServiceType != typeof(IPipelineBehavior<,>)))
            servicios.Add(registro);
        servicios.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));

        servicios.RemoveAll<IContratoAccesoRepository>();
        servicios.RemoveAll<IAlcanceDatosService>();
        servicios.RemoveAll<IUnitOfWork>();
        servicios.RemoveAll<ICurrentUserService>();
        servicios.RemoveAll<TimeProvider>();
        servicios.RemoveAll<IAutorizacionInbound>();
        servicios.AddSingleton<IContratoAccesoRepository>(repositorio);
        servicios.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [contrato.ClienteEmpresarialId], centroIdsVisibles: [contrato.CentroId]));
        servicios.AddSingleton<IUnitOfWork>(unitOfWork);
        servicios.AddSingleton<IBandejaSalidaEventos>(new BandejaSalidaFalsa());
        servicios.AddSingleton<IPoliticaNotaInterna>(new PoliticaNotaInternaFalsa(true));
        servicios.AddSingleton<ITransaccionDeComando>(new TransaccionDeComandoFalsa());
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(Guid.NewGuid()));
        var vigencias = new VigenciasSuspensionFalsas();
        servicios.AddSingleton<IEstadoCumplimientoInboundContext>(vigencias);
        servicios.AddSingleton<IEstadoCumplimientoInboundQueryContext>(vigencias);
        servicios.AddSingleton(TimeProvider.System);
        servicios.AddSingleton<IAutorizacionInbound>(new AutorizacionInboundQuePermite());
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.Add(contrato);
        var actividades = new RetirarConFechaCommandsTests.ActividadesFalsas();
        actividades.Agregar(actividad);
        servicios.AddSingleton<IContratosAccesoQueryContext>(consultas);
        servicios.AddSingleton<IActividadContratoRepository>(actividades);
        servicios.AddSingleton<ITenantActual>(new TenantActualFijo(contrato.TenantId));
        servicios.AddSingleton<IEmpresasQueryContext>(new EmpresasQueryContextFalso());
        servicios.AddSingleton<IEvidenciasInboundQueryContext>(new EvidenciasFalsas());
        servicios.AddSingleton<IVinculoContratoPorCif>(new VincularTenantContratistaCommandTests.VinculoFalso(ResultadoVinculoPorCif.Vinculado));
        servicios.AddSingleton<IBloqueoEmpresaContratistaDelAtajo>(new VincularTenantContratistaCommandTests.BloqueoEmpresaFalso());
        servicios.AddSingleton<ITenantTecDeReferenciaElegible>(new VincularTenantContratistaCommandTests.ElegibilidadFalsa(elegible: true));
        servicios.AddSingleton<IInvalidadorAlcance>(new InvalidadorAlcanceInerte());
        servicios.AddSingleton<ITransaccionDeComando>(new TransaccionDeComandoFalsa());
        servicios.AddSingleton<IInvitacionAltaTecRepository>(new InvitarAlAltaTecCommandTests.InvitacionesFalsas());
        servicios.AddSingleton<ICorreoInvitacionAltaTec>(new InvitarAlAltaTecCommandTests.CorreoFalso());
        servicios.AddSingleton<ILogger<InvitarAlAltaTecCommandHandler>>(NullLogger<InvitarAlAltaTecCommandHandler>.Instance);
        return servicios.BuildServiceProvider();
    }

    private sealed class EvidenciasFalsas : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(Array.Empty<EvidenciaInbound>().AsQueryable());
    }
}
