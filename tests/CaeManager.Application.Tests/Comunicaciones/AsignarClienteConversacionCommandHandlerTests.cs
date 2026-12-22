using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class AsignarClienteConversacionCommandHandlerTests
{
    [Fact]
    public async Task Asigna_el_cliente_a_una_conversacion_de_triage()
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);

        var conversacion = new Conversacion("Correo sin cliente identificado");
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacion);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new AsignarClienteConversacionCommandHandler(conversacionRepositorio, clienteRepositorio, new ContactoWhatsAppRepositorioFalso(), new AlcanceDatosServiceFalso(), unitOfWork, new DescarteCambiosPendientesFalso(), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new AsignarClienteConversacionCommand(conversacion.Id, cliente.Id, conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conversacion.ClienteId.Should().Be(cliente.Id);
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Asignar_cliente_a_una_conversacion_whatsapp_memoriza_el_telefono_en_el_catalogo()
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);

        var conversacion = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), null, Guid.NewGuid());
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacion);

        var contactos = new ContactoWhatsAppRepositorioFalso();
        var handler = new AsignarClienteConversacionCommandHandler(
            conversacionRepositorio, clienteRepositorio, contactos, new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), new DescarteCambiosPendientesFalso(), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new AsignarClienteConversacionCommand(conversacion.Id, cliente.Id, conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contactos.Contactos.Should().ContainSingle(c => c.Telefono == "+34600111222" && c.ClienteId == cliente.Id);
    }

    [Fact]
    public async Task Rechaza_un_cliente_inexistente_sin_tocar_la_conversacion()
    {
        var conversacion = new Conversacion("Correo sin cliente identificado");
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacion);

        var clienteRepositorio = new EmpresaRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new AsignarClienteConversacionCommandHandler(conversacionRepositorio, clienteRepositorio, new ContactoWhatsAppRepositorioFalso(), new AlcanceDatosServiceFalso(), unitOfWork, new DescarteCambiosPendientesFalso(), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new AsignarClienteConversacionCommand(conversacion.Id, Guid.NewGuid(), conversacion.Version), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        conversacion.ClienteId.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_otra_version_de_la_que_se_vio_responde_conflicto_y_no_asigna(bool sinVersion)
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var conversacion = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), null, Guid.NewGuid());
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacion);
        var contactos = new ContactoWhatsAppRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new AsignarClienteConversacionCommandHandler(
            conversacionRepositorio, clienteRepositorio, contactos, new AlcanceDatosServiceFalso(), unitOfWork, new DescarteCambiosPendientesFalso(), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new AsignarClienteConversacionCommand(conversacion.Id, cliente.Id, sinVersion ? Guid.Empty : Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        conversacion.ClienteId.Should().BeNull();
        contactos.Contactos.Should().BeEmpty("el teléfono apuntado encamina también las conversaciones siguientes");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Solo se decide otra vez por el teléfono registrado a la vez; cualquier otro rechazo de la base sigue siendo un error.</summary>
    [Theory]
    [InlineData("23505", "IX_Otra_Cosa")]
    [InlineData("23505", null)]
    [InlineData("23514", AsignarClienteConversacionCommandHandler.IndiceTelefonoUnico)]
    public async Task Un_rechazo_de_la_base_que_no_es_el_del_telefono_no_se_traduce_ni_se_reintenta(string estado, string? restriccion)
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var conversacion = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), null, Guid.NewGuid());
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacion);
        var guardado = new GuardadoQueRechaza(estado, restriccion);
        var handler = new AsignarClienteConversacionCommandHandler(
            conversacionRepositorio, clienteRepositorio, new ContactoWhatsAppRepositorioFalso(), new AlcanceDatosServiceFalso(), guardado,
            new DescarteCambiosPendientesFalso(), new TransaccionDeComandoFalsa());

        var asignar = () => handler.Handle(
            new AsignarClienteConversacionCommand(conversacion.Id, cliente.Id, conversacion.Version), CancellationToken.None);

        await asignar.Should().ThrowAsync<DbUpdateException>();
        guardado.Intentos.Should().Be(1);
    }

    private sealed class GuardadoQueRechaza(string estado, string? restriccion) : IUnitOfWork
    {
        public int Intentos { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Intentos++;
            throw new DbUpdateException("La base lo ha rechazado.", new Rechazo(estado, restriccion));
        }
    }

    private sealed class Rechazo : DbException
    {
        public Rechazo(string estado, string? restriccion)
        {
            SqlState = estado;
            Data["ConstraintName"] = restriccion;
        }

        public override string? SqlState { get; }
    }

    [Fact]
    public void Sin_la_version_que_se_vio_no_pasa_la_validacion()
    {
        var validador = new AsignarClienteConversacionCommandValidator();

        validador.Validate(new AsignarClienteConversacionCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty)).Errors
            .Should().ContainSingle().Which.PropertyName.Should().Be(nameof(AsignarClienteConversacionCommand.VersionVista));
        validador.Validate(new AsignarClienteConversacionCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())).IsValid.Should().BeTrue();
    }
}
