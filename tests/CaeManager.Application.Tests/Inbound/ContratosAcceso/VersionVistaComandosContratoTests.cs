using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Actualizar y Renovar un contrato de acceso exigen la versión que el usuario vio en pantalla (E09). La versión vacía la
/// rechaza el handler, con el código contractual <c>ContratoAcceso.VersionRequerida</c> y tras comprobar el alcance: el
/// validador no la rechaza, porque su <c>ValidationException</c> se saltaría ese código y el alcance.
/// </summary>
public class VersionVistaComandosContratoTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);

    [Theory]
    [InlineData(typeof(ActualizarContratoAccesoCommand))]
    [InlineData(typeof(RenovarContratoAccesoCommand))]
    public void El_constructor_exige_la_version_vista(Type tipo)
    {
        var version = tipo.GetConstructors().Single().GetParameters().Single(p => p.Name == "Version");
        version.IsOptional.Should().BeFalse();
    }

    [Fact]
    public void Actualizar_no_rechaza_la_version_vacia_en_la_validacion_el_codigo_sale_del_handler()
    {
        var validador = new ActualizarContratoAccesoCommandValidator();

        validador.Validate(new ActualizarContratoAccesoCommand(Guid.NewGuid(), null, "Nota", Guid.Empty)).IsValid.Should().BeTrue();
        validador.Validate(new ActualizarContratoAccesoCommand(Guid.Empty, null, "Nota", Guid.NewGuid())).IsValid.Should().BeFalse(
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Por_el_pipeline_de_MediatR_la_version_vacia_devuelve_VersionRequerida_sin_excepcion_ni_guardado(bool renovar)
    {
        var clienteEmpresarial = Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(clienteEmpresarial, Guid.NewGuid(), Guid.NewGuid(), Inicio, null, "Nota");
        var repositorio = new ContratoAccesoRepositorioFalso();
        repositorio.Agregar(contrato);
        var unitOfWork = new UnitOfWorkFalso();
        await using var proveedor = Pipeline(repositorio, unitOfWork, clienteEmpresarial);
        var mediador = proveedor.GetRequiredService<ISender>();

        var resultado = renovar
            ? await mediador.Send(new RenovarContratoAccesoCommand(contrato.Id, DiaDeNegocio.Hoy().AddDays(40), Guid.Empty))
            : await mediador.Send(new ActualizarContratoAccesoCommand(contrato.Id, DiaDeNegocio.Hoy().AddDays(40), "Cambiada", Guid.Empty));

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
    private static ServiceProvider Pipeline(ContratoAccesoRepositorioFalso repositorio, UnitOfWorkFalso unitOfWork, Guid clienteEmpresarial)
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
        servicios.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteEmpresarial]));
        servicios.AddSingleton<IUnitOfWork>(unitOfWork);
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(Guid.NewGuid()));
        servicios.AddSingleton(TimeProvider.System);
        servicios.AddSingleton<IAutorizacionInbound>(new AutorizacionInboundQuePermite());
        return servicios.BuildServiceProvider();
    }
}
