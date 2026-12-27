using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Clientes.Commands.EliminarCliente;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Centros;

/// <summary>
/// El alta de un Centro con la baja de su Cliente empresarial, y la baja de un Centro con el alta de una Asignación, con
/// PostgreSQL y en los dos órdenes. Una transacción testigo retiene el candado hasta que las dos operaciones lo esperan, y se
/// ponen en la cola de una en una: PostgreSQL las despierta en ese orden. Sin el candado, una terminaría sin esperar y la
/// prueba falla ahí.
/// </summary>
public class AltaYBajaDeCentroALaVezTests : IAsyncLifetime
{
    private const string EspacioAltas = "app.altas_acreditacion_empresa:";
    private static readonly DateOnly Alta = new(2026, 1, 15);

    private readonly string _conexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _cliente;
    private Guid _contratista;
    private Guid _trabajador;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
        var cliente = Empresa.CrearComoCliente("Conservas Ficticias, S.A.", "B12345674", false, null, null);
        var contratista = new Empresa("Montajes Ficticios, S.L.", "B87654323");
        contexto.Empresas.AddRange(cliente, contratista);
        await contexto.SaveChangesAsync();
        var trabajador = Trabajador.DeEmpresa(contratista.Id, "Ana", "García", "77189989B");
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();
        (_cliente, _contratista, _trabajador) = (cliente.Id, contratista.Id, trabajador.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_conexion);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_alta_de_un_Centro_y_la_baja_de_su_Cliente_empresarial_no_confirman_las_dos(bool lote, bool primeroLaBaja)
    {
        Func<Task<bool>> alta = CrearCentroAsync, baja = () => DarDeBajaClienteAsync(lote);

        var (primera, segunda) = await EnOrdenAsync(
            CandadoEmpresaPropia.Espacio, primeroLaBaja ? baja : alta, primeroLaBaja ? alta : baja);

        primera.Should().BeTrue();
        segunda.Should().BeFalse("decide con lo que confirmó la primera");
        await using var lectura = CrearContexto();
        (await lectura.Centros.AnyAsync(c => c.ClienteId == _cliente))
            .Should().Be(await lectura.Empresas.AnyAsync(e => e.Id == _cliente), "un Centro activo tiene su Cliente empresarial activo");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_baja_de_un_Centro_y_el_alta_de_una_Asignacion_no_dejan_una_activa(bool lote, bool primeroLaBaja)
    {
        var centro = await SembrarCentroAsync();
        Func<Task<bool>> alta = () => AsignarAsync(centro), baja = () => DarDeBajaCentroAsync(centro, lote);

        var (primera, segunda) = await EnOrdenAsync(EspacioAltas, primeroLaBaja ? baja : alta, primeroLaBaja ? alta : baja);

        primera.Should().BeTrue();
        segunda.Should().Be(!primeroLaBaja, "a un Centro de baja no se asigna, y la baja cierra la Asignación que ya estaba");
        await using var lectura = CrearContexto();
        (await lectura.Centros.AnyAsync(c => c.Id == centro)).Should().BeFalse();
        (await lectura.Asignaciones.CountAsync(a => a.CentroId == centro && a.FechaBaja == null)).Should().Be(0);
        (await lectura.Asignaciones.CountAsync(a => a.CentroId == centro)).Should().Be(primeroLaBaja ? 0 : 1);
    }

    [Fact]
    public async Task La_baja_cierra_la_Asignacion_que_el_contexto_recordaba_cerrada_y_otra_sesion_reabrio()
    {
        var centro = await SembrarCentroAsync();
        await using var contexto = CrearContexto();
        var asignacion = new Asignacion(_trabajador, centro, Alta);
        asignacion.DarDeBaja(Alta.AddDays(10));
        contexto.Asignaciones.Add(asignacion);
        await contexto.SaveChangesAsync();
        await using (var otra = CrearContexto())
        {
            (await otra.Asignaciones.SingleAsync(a => a.Id == asignacion.Id)).ReactivarAlta();
            await otra.SaveChangesAsync();
        }

        (await DarDeBajaCentroAsync(centro, lote: false, contexto)).Should().BeTrue();

        await using var lectura = CrearContexto();
        (await lectura.Asignaciones.SingleAsync(a => a.Id == asignacion.Id)).EstaActiva.Should().BeFalse();
    }

    private async Task<(bool Primera, bool Segunda)> EnOrdenAsync(string espacio, Func<Task<bool>> primera, Func<Task<bool>> segunda)
    {
        var clave = espacio + _tenant;
        await using var testigo = CrearContexto();
        await using var transaccion = await testigo.Database.BeginTransactionAsync();
        await testigo.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");

        var una = primera();
        var esperaUna = await EsperanElCandadoAsync(clave, 1, una);
        var otra = segunda();
        var esperanDos = await EsperanElCandadoAsync(clave, 2, una, otra);
        await transaccion.CommitAsync();

        var resultados = await Task.WhenAll(una, otra);
        (esperaUna && esperanDos).Should().BeTrue("las dos comprueban y guardan bajo el mismo candado");
        return (resultados[0], resultados[1]);
    }

    private async Task<bool> EsperanElCandadoAsync(string clave, int esperados, params Task[] operaciones)
    {
        await using var lectura = CrearContexto();
        for (var intento = 0; intento < 300 && !operaciones.Any(o => o.IsCompleted); intento++)
        {
            var esperando = await lectura.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value"
                FROM pg_locks l
                JOIN pg_database d ON d.oid = l.database
                WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database()
                  AND ((l.classid::bigint << 32) | l.objid::bigint) = hashtextextended({clave}, 0)
                """).SingleAsync();
            if (esperando >= esperados) return true;
            await Task.Delay(100);
        }

        return false;
    }

    private async Task<bool> CrearCentroAsync()
    {
        await using var contexto = CrearContexto();
        return (await new CrearCentroCommandHandler(new CentroRepository(contexto), contexto,
                new RequisitosMinimosDeCentro(contexto, new TipoDocumentoCentroRepository(contexto)), new AlcanceDatosServiceFalso(), contexto,
                Limite(contexto), new InvalidadorAlcanceInerte())
            .Handle(new CrearCentroCommand(_cliente, _contratista, "Planta nueva", null, null, null, null), CancellationToken.None))
            .EsExitoso;
    }

    private async Task<bool> DarDeBajaClienteAsync(bool lote)
    {
        await using var contexto = CrearContexto();
        var repositorio = new EmpresaRepository(contexto);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        if (lote)
            return (await new EliminarClientesCommandHandler(repositorio, new AlcanceDatosServiceFalso(), contexto, usuario,
                Limite(contexto), new InvalidadorAlcanceInerte()).Handle(new([_cliente]), CancellationToken.None)).Valor.Eliminados == 1;
        return (await new EliminarClienteCommandHandler(repositorio, new AlcanceDatosServiceFalso(), contexto, usuario,
            Limite(contexto), new InvalidadorAlcanceInerte()).Handle(new(_cliente), CancellationToken.None)).EsExitoso;
    }

    private async Task<bool> AsignarAsync(Guid centro)
    {
        await using var contexto = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso();
        var autoridad = new AutoridadAsignacionesService(contexto,
            new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador), alcance, new SesionPrivilegiadaAusente());
        return (await new CrearAsignacionCommandHandler(new AsignacionRepository(contexto), autoridad,
                AltaAcreditacionesDePrueba.Con(contexto), contexto, Serializacion(contexto), new InvalidadorAlcanceInerte())
            .Handle(new CrearAsignacionCommand(_trabajador, centro, Alta), CancellationToken.None)).EsExitoso;
    }

    private async Task<bool> DarDeBajaCentroAsync(Guid centro, bool lote)
    {
        await using var contexto = CrearContexto();
        return await DarDeBajaCentroAsync(centro, lote, contexto);
    }

    private async Task<bool> DarDeBajaCentroAsync(Guid centro, bool lote, CaeManagerDbContext contexto)
    {
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        if (lote)
            return (await new EliminarCentrosCommandHandler(new CentroRepository(contexto), new AsignacionRepository(contexto),
                    new AlcanceDatosServiceFalso(), contexto, usuario, Serializacion(contexto), new InvalidadorAlcanceInerte(), new TenantActualAmbiental { TenantId = _tenant })
                .Handle(new EliminarCentrosCommand([centro]), CancellationToken.None)).Valor.Eliminados == 1;
        return (await new EliminarCentroCommandHandler(new CentroRepository(contexto), new AsignacionRepository(contexto),
                new AlcanceDatosServiceFalso(), contexto, usuario, Serializacion(contexto), new InvalidadorAlcanceInerte(), new TenantActualAmbiental { TenantId = _tenant })
            .Handle(new EliminarCentroCommand(centro), CancellationToken.None)).EsExitoso;
    }

    private async Task<Guid> SembrarCentroAsync()
    {
        await using var contexto = CrearContexto();
        var centro = new Centro(_cliente, _contratista, "Planta de siempre");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        return centro.Id;
    }

    private LimiteEmpresaPropia Limite(CaeManagerDbContext contexto) =>
        new(contexto, Actual(), new AlertaOperativaInerte(),
            new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), Actual()));

    private SerializacionAltasAcreditacionEmpresa Serializacion(CaeManagerDbContext contexto) =>
        new(contexto, new TransaccionDeComando(contexto), Actual());

    private TenantActualAmbiental Actual() => new() { TenantId = _tenant };

    private CaeManagerDbContext CrearContexto()
    {
        var actual = Actual();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_conexion, o => o.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), actual);
    }
}
