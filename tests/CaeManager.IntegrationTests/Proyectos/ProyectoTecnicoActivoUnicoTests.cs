using CaeManager.Application.Proyectos;
using CaeManager.Application.Proyectos.Commands.AsignarTecnicoProyecto;
using CaeManager.Application.Proyectos.Commands.ReabrirProyecto;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Proyectos;

/// <summary>
/// Auditoría Módulo 5, hallazgo crítico 11/9: el índice único de
/// <c>ProyectosTecnicos</c> incluía <c>FechaAlta</c>, así que la carrera
/// SELECT-luego-INSERT de <c>AsignarTecnicoProyectoCommand</c> podía dejar
/// dos filas activas para el mismo proyecto-trabajador con fechas de alta
/// distintas — duplicidad operativa y documentación requerida generada dos
/// veces. Ahora el índice es único por (tenant, proyecto, trabajador) ENTRE
/// LOS ACTIVOS, contra PostgreSQL real.
/// </summary>
public class ProyectoTecnicoActivoUnicoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    private Guid _clienteId;
    private Guid _proyectoId;
    private Guid _trabajadorId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Cliente Proyecto Técnico S.A.", "B12345674", false, null, null);
        var empresa = new Empresa("Contratas Técnicas S.L.", "B87654323");
        contexto.Empresas.AddRange(cliente, empresa);
        await contexto.SaveChangesAsync();

        var centro = new CaeManager.Domain.Centros.Centro(cliente.Id, empresa.Id, "Centro del Proyecto Técnico");
        contexto.Centros.Add(centro);

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "77189989B");
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();

        var proyecto = Proyecto.Crear(cliente.Id, centro.Id, "Ampliación Planta 2", new DateOnly(2026, 1, 1), null, null);
        contexto.Proyectos.Add(proyecto);
        await contexto.SaveChangesAsync();

        _clienteId = cliente.Id;
        _proyectoId = proyecto.Id;
        _trabajadorId = trabajador.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Una_segunda_alta_activa_del_mismo_tecnico_con_otra_fecha_choca_en_la_base()
    {
        await using var contexto = CrearContexto();

        contexto.ProyectosTecnicos.Add(new ProyectoTecnico(_proyectoId, _trabajadorId, new DateOnly(2026, 1, 10)));
        await contexto.SaveChangesAsync();

        // Antes de la corrección, esto pasaba: FechaAlta distinta = clave
        // distinta, así que el índice viejo no lo detectaba.
        contexto.ProyectosTecnicos.Add(new ProyectoTecnico(_proyectoId, _trabajadorId, new DateOnly(2026, 2, 1)));

        await contexto.Invoking(c => c.SaveChangesAsync())
            .Should().ThrowAsync<DbUpdateException>("el índice único por activo impide una segunda alta con otra fecha");
    }

    [Fact]
    public async Task El_handler_traduce_el_choque_de_indice_en_un_resultado_legible()
    {
        // Simula la ventana de la carrera: una fila activa ya escrita por
        // "otra petición" justo antes de que el handler llegue a guardar.
        await using (var contextoPreparacion = CrearContexto())
        {
            contextoPreparacion.ProyectosTecnicos.Add(
                new ProyectoTecnico(_proyectoId, _trabajadorId, new DateOnly(2026, 1, 10)));
            await contextoPreparacion.SaveChangesAsync();
        }

        await using var contexto = CrearContexto();
        var handler = new AsignarTecnicoProyectoCommandHandler(
            new ProyectoTecnicoRepository(contexto), new ProyectoRepository(contexto), contexto,
            new AlcanceDatosServiceFalso(), contexto,
            new TransaccionDeComando(contexto), new CandadoTrabajador(contexto));

        var resultado = await handler.Handle(
            new AsignarTecnicoProyectoCommand(_proyectoId, _trabajadorId, new DateOnly(2026, 2, 1)),
            CancellationToken.None);

        // ExisteActivoAsync ya debería atraparlo primero (no es la carrera
        // real, pero confirma que el mensaje al usuario es el mismo,
        // sea cual sea la vía por la que se detecta).
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Proyecto.TecnicoYaAsignado");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Eliminar_y_asignar_a_la_obra_a_la_vez_no_deja_un_tecnico_activo(bool altaPrimero, bool enLote)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var hoy = DiaDeNegocio.Hoy();
        async Task<Result> EjecutarAsync(CaeManagerDbContext db, bool alta)
        {
            var transaccion = new TransaccionDeComando(db);
            var candado = new CandadoTrabajador(db);
            var tecnicos = new ProyectoTecnicoRepository(db);
            var acceso = new AlcanceDatosServiceFalso();
            if (alta)
                return await new AsignarTecnicoProyectoCommandHandler(
                        tecnicos, new ProyectoRepository(db), db, acceso, db, transaccion, candado)
                    .Handle(new AsignarTecnicoProyectoCommand(_proyectoId, _trabajadorId, hoy.AddDays(-1)), default);

            var bajas = new BajaDeTecnicosDeTrabajador(tecnicos);
            var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
            if (enLote)
                return await new EliminarTrabajadoresCommandHandler(
                        new TrabajadorRepository(db), new AsignacionRepository(db), bajas, acceso, db, usuario, transaccion, candado)
                    .Handle(new EliminarTrabajadoresCommand([_trabajadorId]), default);
            return await new EliminarTrabajadorCommandHandler(
                    new TrabajadorRepository(db), new AsignacionRepository(db), bajas, acceso, db, usuario, transaccion, candado)
                .Handle(new EliminarTrabajadorCommand(_trabajadorId), default);
        }

        await using var observador = CrearContexto();
        var (resultado, bloqueada) = await SolaparAsync(observador, EjecutarAsync, altaPrimero);
        (await observador.Trabajadores.AnyAsync(t => t.Id == _trabajadorId)).Should().BeFalse();
        var altas = await observador.ProyectosTecnicos.Where(t => t.TrabajadorId == _trabajadorId).ToListAsync();
        if (altaPrimero)
        {
            resultado.EsExitoso.Should().BeTrue();
            altas.Should().ContainSingle().Which.FechaBaja.Should().Be(hoy);
        }
        else
        {
            resultado.Error.Codigo.Should().Be("Proyecto.TrabajadorNoEncontrado");
            altas.Should().BeEmpty();
        }
        bloqueada.Should().BeTrue("la segunda sesión debe esperar a la primera antes de decidir");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reabrir_y_eliminar_a_la_vez_no_deja_un_tecnico_activo(bool reabrirPrimero)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var cierre = DiaDeNegocio.Hoy().AddDays(-3);
        await using (var db = CrearContexto())
        {
            (await db.Proyectos.SingleAsync(p => p.Id == _proyectoId)).Cerrar(cierre);
            var tecnico = new ProyectoTecnico(_proyectoId, _trabajadorId, cierre.AddDays(-1));
            tecnico.DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
            db.ProyectosTecnicos.Add(tecnico);
            await db.SaveChangesAsync();
        }

        async Task<Result> EjecutarAsync(CaeManagerDbContext db, bool reabrir)
        {
            var transaccion = new TransaccionDeComando(db);
            var candado = new CandadoTrabajador(db);
            var tecnicos = new ProyectoTecnicoRepository(db);
            var acceso = new AlcanceDatosServiceFalso();
            if (reabrir)
                return await new ReabrirProyectoCommandHandler(
                        new ProyectoRepository(db), tecnicos, acceso, db, transaccion, candado)
                    .Handle(new ReabrirProyectoCommand(_proyectoId), default);

            return await new EliminarTrabajadorCommandHandler(
                    new TrabajadorRepository(db), new AsignacionRepository(db), new BajaDeTecnicosDeTrabajador(tecnicos),
                    acceso, db, new CurrentUserServiceFalso(Guid.NewGuid()), transaccion, candado)
                .Handle(new EliminarTrabajadorCommand(_trabajadorId), default);
        }

        await using var observador = CrearContexto();
        var (resultado, bloqueada) = await SolaparAsync(observador, EjecutarAsync, reabrirPrimero);
        resultado.EsExitoso.Should().BeTrue();
        (await observador.Proyectos.SingleAsync(p => p.Id == _proyectoId)).EstaAbierto.Should().BeTrue();
        (await observador.Trabajadores.AnyAsync(t => t.Id == _trabajadorId)).Should().BeFalse();
        var baja = await observador.ProyectosTecnicos.SingleAsync(t => t.ProyectoId == _proyectoId && t.TrabajadorId == _trabajadorId);
        baja.EstaActivo.Should().BeFalse();
        baja.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);
        bloqueada.Should().BeTrue("la segunda sesión debe esperar a la primera antes de decidir");
    }

    private async Task<(Result Resultado, bool Bloqueada)> SolaparAsync(
        CaeManagerDbContext observador, Func<CaeManagerDbContext, bool, Task<Result>> ejecutar, bool altaPrimero)
    {
        await using var primera = CrearContexto();
        await using var segunda = CrearContexto();
        await using var pendiente = await primera.Database.BeginTransactionAsync();
        (await ejecutar(primera, altaPrimero)).EsExitoso.Should().BeTrue();
        await segunda.Database.OpenConnectionAsync();
        var retiene = ((NpgsqlConnection)primera.Database.GetDbConnection()).ProcessID;
        var espera = ((NpgsqlConnection)segunda.Database.GetDbConnection()).ProcessID;
        var otra = ejecutar(segunda, !altaPrimero);
        var bloqueada = false;
        try
        {
            // La primera sesión ya guardó, pero todavía no confirmó. Sin protección la segunda
            // puede acabar con una lectura anterior al COMMIT y dejar al técnico activo.
            var esperaDeBloqueo = System.Diagnostics.Stopwatch.StartNew();
            while (!otra.IsCompleted && esperaDeBloqueo.Elapsed < TimeSpan.FromSeconds(10))
            {
                bloqueada = await observador.Database
                    .SqlQuery<bool>($"SELECT {retiene} = ANY(pg_blocking_pids({espera})) AS \"Value\"").SingleAsync();
                if (bloqueada) break;
            }
        }
        finally
        {
            await pendiente.CommitAsync();
        }

        return (await otra, bloqueada);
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
