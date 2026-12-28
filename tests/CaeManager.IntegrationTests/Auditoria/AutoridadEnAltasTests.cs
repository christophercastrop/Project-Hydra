using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Proyectos.Commands.CrearProyecto;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Application.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Centro = CaeManager.Domain.Centros.Centro;

namespace CaeManager.IntegrationTests.Auditoria;

/// <summary>
/// Auditoría Módulo 5, hallazgo crítico 5/9: las altas de Centro, Trabajador
/// y Proyecto solo comprobaban que los Ids referenciados EXISTIERAN en el
/// tenant, no que el actor tuviera autoridad de cartera sobre ellos. Un
/// gestor podía crear datos dentro de la cartera de otro, o incorporar un
/// trabajador a una organización ajena, con solo conocer sus Ids.
/// </summary>
public class AutoridadEnAltasTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task No_se_puede_crear_un_centro_para_un_cliente_fuera_de_la_cartera()
    {
        Guid clienteId, empresaId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Ajeno Alta Centro S.A.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa Alta Centro S.L.", "B87654323");
            contexto.Empresas.AddRange(cliente, empresa);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
            empresaId = empresa.Id;
        }

        await using var contextoAlta = CrearContexto();
        var handler = new CrearCentroCommandHandler(
            new CentroRepository(contextoAlta), contextoAlta,
            new RequisitosMinimosDeCentro(contextoAlta, new TipoDocumentoCentroRepository(contextoAlta)),
            new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]), contextoAlta,
            new LimiteEmpresaPropiaSinAplicar(), new InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(
            new CrearCentroCommand(clienteId, empresaId, "Centro Ajeno", null, null, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Centro.ClienteNoEncontrado");
        (await contextoAlta.Centros.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Crear_centro_resuelve_cada_referencia_antes_de_continuar()
    {
        await using var contexto = CrearContexto();
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente Alta Centro S.A.", "B12345674", false, null, null);
        var empresaVinculada = new Empresa("Empresa Alta Centro S.L.", "B87654323");
        contexto.Empresas.AddRange(clienteEmpresarial, empresaVinculada);
        await contexto.SaveChangesAsync();

        var comando = new CrearCentroCommand(clienteEmpresarial.Id, Guid.NewGuid(), "Centro nuevo", null, null, null, null);
        var sinCartera = CrearManejador(new AlcanceDatosServiceFalso(clienteIds: [], empresaIdsParaGestion: []));

        var clienteEmpresarialAusente = await sinCartera.Handle(comando with { ClienteId = Guid.NewGuid() }, CancellationToken.None);
        var clienteEmpresarialFueraDeCartera = await sinCartera.Handle(comando, CancellationToken.None);

        clienteEmpresarialAusente.EsFallido.Should().BeTrue();
        clienteEmpresarialFueraDeCartera.EsFallido.Should().BeTrue();
        clienteEmpresarialAusente.Error.Codigo.Should().Be("Centro.ClienteNoEncontrado");
        clienteEmpresarialFueraDeCartera.Error.Codigo.Should().Be(clienteEmpresarialAusente.Error.Codigo);
        clienteEmpresarialFueraDeCartera.Error.Mensaje.Should().Be(clienteEmpresarialAusente.Error.Mensaje);

        var conCartera = CrearManejador(new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id], empresaIdsParaGestion: []));
        var empresaAusente = await conCartera.Handle(comando, CancellationToken.None);
        var empresaFueraDeCartera = await conCartera.Handle(comando with { EmpresaId = empresaVinculada.Id }, CancellationToken.None);

        empresaAusente.EsFallido.Should().BeTrue();
        empresaFueraDeCartera.EsFallido.Should().BeTrue();
        empresaAusente.Error.Codigo.Should().Be("Centro.EmpresaNoEncontrada");
        empresaFueraDeCartera.Error.Codigo.Should().Be(empresaAusente.Error.Codigo);
        empresaFueraDeCartera.Error.Mensaje.Should().Be(empresaAusente.Error.Mensaje);
        (await contexto.Centros.CountAsync()).Should().Be(0);
        (await contexto.TiposDocumentoCentros.CountAsync()).Should().Be(0);

        CrearCentroCommandHandler CrearManejador(AlcanceDatosServiceFalso alcanceDatos) => new(
            new CentroRepository(contexto), contexto, new RequisitosMinimosDeCentro(contexto, new TipoDocumentoCentroRepository(contexto)), alcanceDatos, contexto,
            new LimiteEmpresaPropiaSinAplicar(), new InvalidadorAlcanceInerte());
    }

    [Fact]
    public async Task No_se_puede_incorporar_un_trabajador_a_una_empresa_fuera_de_la_cartera()
    {
        Guid empresaId;
        await using (var contexto = CrearContexto())
        {
            var empresa = new Empresa("Empresa Ajena Alta Trabajador S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            empresaId = empresa.Id;
        }

        await using var contextoAlta = CrearContexto();
        var handler = new CrearTrabajadorCommandHandler(
            new TrabajadorRepository(contextoAlta), contextoAlta, new CatalogoTrabajadoresEmpresaRepository(contextoAlta),
            new AlcanceDatosServiceFalso(empresaIds: [Guid.NewGuid()]), contextoAlta);

        var resultado = await handler.Handle(
            new CrearTrabajadorCommand(
                empresaId, null, "Secuestrado", "Trabajador", "77189989B", null, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Trabajador.EmpresaNoEncontrada");
        (await contextoAlta.Trabajadores.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task No_se_puede_crear_un_proyecto_para_un_cliente_fuera_de_la_cartera()
    {
        Guid clienteId, centroId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Ajeno Alta Proyecto S.A.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa Alta Proyecto S.L.", "B87654323");
            contexto.Empresas.AddRange(cliente, empresa);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro Alta Proyecto");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            clienteId = cliente.Id;
            centroId = centro.Id;
        }

        await using var contextoAlta = CrearContexto();
        var handler = new CrearProyectoCommandHandler(
            new ProyectoRepository(contextoAlta), contextoAlta,
            new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]), contextoAlta,
            contextoAlta, contextoAlta, new ProyectoRequisitoRepository(contextoAlta), contextoAlta);

        var resultado = await handler.Handle(
            new CrearProyectoCommand(clienteId, centroId, "Proyecto Ajeno", new DateOnly(2026, 1, 1), null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Proyecto.CentroNoEncontrado");
    }

    [Fact]
    public async Task Crear_proyecto_solo_informa_de_pertenencia_con_ambas_referencias_autorizadas()
    {
        await using var contexto = CrearContexto();
        var clienteEmpresarialSolicitado = Empresa.CrearComoCliente("Cliente Solicitado Alta Proyecto S.A.", "B12345674", false, null, null);
        var clienteEmpresarialDelCentro = Empresa.CrearComoCliente("Cliente del Centro Alta Proyecto S.A.", "B87654323", false, null, null);
        var empresaVinculada = new Empresa("Empresa Alta Proyecto S.L.", "B12345682");
        contexto.Empresas.AddRange(clienteEmpresarialSolicitado, clienteEmpresarialDelCentro, empresaVinculada);
        await contexto.SaveChangesAsync();

        var centro = new Centro(clienteEmpresarialDelCentro.Id, empresaVinculada.Id, "Centro Alta Proyecto");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();

        var comando = new CrearProyectoCommand(clienteEmpresarialSolicitado.Id, centro.Id, "Proyecto nuevo", new DateOnly(2026, 1, 1), null, null);
        var comandoConCentroAusente = comando with { CentroId = Guid.NewGuid() };

        Guid[][] ambitosEfectivos = [[], [clienteEmpresarialSolicitado.Id], [clienteEmpresarialDelCentro.Id]];
        foreach (var clientesEmpresarialesVisibles in ambitosEfectivos)
        {
            var manejador = CrearManejador(clientesEmpresarialesVisibles);
            var centroAusente = await manejador.Handle(comandoConCentroAusente, CancellationToken.None);
            var referenciaFueraDeCartera = await manejador.Handle(comando, CancellationToken.None);

            centroAusente.EsFallido.Should().BeTrue();
            referenciaFueraDeCartera.EsFallido.Should().BeTrue();
            centroAusente.Error.Codigo.Should().Be("Proyecto.CentroNoEncontrado");
            referenciaFueraDeCartera.Error.Codigo.Should().Be(centroAusente.Error.Codigo);
            referenciaFueraDeCartera.Error.Mensaje.Should().Be(centroAusente.Error.Mensaje);
        }

        var autorizado = CrearManejador([clienteEmpresarialSolicitado.Id, clienteEmpresarialDelCentro.Id]);
        var pertenenciaIncorrecta = await autorizado.Handle(comando, CancellationToken.None);

        pertenenciaIncorrecta.EsFallido.Should().BeTrue();
        pertenenciaIncorrecta.Error.Codigo.Should().Be("Proyecto.CentroNoPerteneceACliente");
        pertenenciaIncorrecta.Error.Mensaje.Should().Be("Este centro no pertenece al Cliente seleccionado.");
        (await contexto.Proyectos.CountAsync()).Should().Be(0);
        (await contexto.ProyectosRequisitos.CountAsync()).Should().Be(0);

        CrearProyectoCommandHandler CrearManejador(IReadOnlyList<Guid> clientesEmpresarialesVisibles) => new(
            new ProyectoRepository(contexto), contexto, new AlcanceDatosServiceFalso(clienteIds: clientesEmpresarialesVisibles),
            contexto, contexto, contexto, new ProyectoRequisitoRepository(contexto), contexto);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
