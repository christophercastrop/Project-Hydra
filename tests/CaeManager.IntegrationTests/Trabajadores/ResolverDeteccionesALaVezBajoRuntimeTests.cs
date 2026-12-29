using CaeManager.Application.Proyectos;
using System.Diagnostics;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionAusente;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionNuevo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Trabajadores;

/// <summary>
/// Una detección se decide una vez y sobre el Documento en uso, aunque otra persona la decida o renueve el Documento a la vez.
/// Con <c>cae_app_runtime</c> y RLS: el bloqueo va en SQL directo y solo PostgreSQL lo demuestra. En cada caso la primera
/// operación queda escrita y sin confirmar mientras empieza la segunda.
/// </summary>
public class ResolverDeteccionesALaVezBajoRuntimeTests
{
    private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);

    private readonly Guid _tenantPropietario = Guid.NewGuid();
    private readonly TenantActualAmbiental _tenant = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dos_decisiones_a_la_vez_sobre_una_ausencia_dejan_la_primera(bool primeraDaDeBaja)
    {
        await using var arnes = await CrearArnesAsync();
        var datos = await SembrarAsync(arnes);

        var (primera, segunda) = await SolaparAsync(arnes,
            contexto => ResolverAusenteAsync(contexto, datos.AusenteId, primeraDaDeBaja),
            contexto => ResolverAusenteAsync(contexto, datos.AusenteId, !primeraDaDeBaja));

        primera.EsExitoso.Should().BeTrue();
        segunda.EsFallido.Should().BeTrue();
        segunda.Error.Codigo.Should().Be("Deteccion.YaResuelta");
        await ComprobarAsync(arnes, async contexto =>
        {
            (await contexto.Trabajadores.AnyAsync(t => t.Id == datos.TrabajadorId)).Should().Be(!primeraDaDeBaja);
            (await contexto.DeteccionesTrabajador.SingleAsync(d => d.Id == datos.AusenteId)).AccionTomada
                .Should().Be(primeraDaDeBaja ? "Desactivado" : "Mantenido");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dos_decisiones_a_la_vez_sobre_una_persona_nueva_dejan_la_primera(bool primeraCrea)
    {
        await using var arnes = await CrearArnesAsync();
        var datos = await SembrarAsync(arnes);

        var (primera, segunda) = await SolaparAsync(arnes,
            contexto => ResolverNuevoAsync(contexto, datos.NuevoId, primeraCrea),
            contexto => ResolverNuevoAsync(contexto, datos.NuevoId, !primeraCrea));

        primera.EsExitoso.Should().BeTrue();
        segunda.EsFallido.Should().BeTrue();
        segunda.Error.Codigo.Should().Be("Deteccion.YaResuelta");
        await ComprobarAsync(arnes, async contexto =>
        {
            (await contexto.Trabajadores.CountAsync()).Should().Be(primeraCrea ? 2 : 1);
            (await contexto.DeteccionesTrabajador.SingleAsync(d => d.Id == datos.NuevoId)).AccionTomada
                .Should().Be(primeraCrea ? "Creado" : "Descartado");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_deteccion_no_se_resuelve_si_su_Documento_se_esta_renovando(bool ausente)
    {
        await using var arnes = await CrearArnesAsync();
        var datos = await SembrarAsync(arnes);

        var (renovacion, resolucion) = await SolaparAsync(arnes,
            contexto => RenovarAsync(contexto, datos.DocumentoId),
            contexto => ausente
                ? ResolverAusenteAsync(contexto, datos.AusenteId, desactivar: true)
                : ResolverNuevoAsync(contexto, datos.NuevoId, crear: true));

        renovacion.EsExitoso.Should().BeTrue();
        resolucion.EsFallido.Should().BeTrue();
        resolucion.Error.Codigo.Should().Be("Deteccion.NoEncontrada");
        await ComprobarAsync(arnes, async contexto =>
        {
            (await contexto.Trabajadores.Select(t => t.Id).ToListAsync()).Should().Equal(datos.TrabajadorId);
            (await contexto.DeteccionesTrabajador.AnyAsync(d => d.Resuelta)).Should().BeFalse();
        });
    }

    [Fact]
    public async Task Renovar_el_Documento_espera_a_la_decision_en_curso_y_las_dos_se_guardan()
    {
        await using var arnes = await CrearArnesAsync();
        var datos = await SembrarAsync(arnes);

        var (resolucion, renovacion) = await SolaparAsync(arnes,
            contexto => ResolverAusenteAsync(contexto, datos.AusenteId, desactivar: true),
            contexto => RenovarAsync(contexto, datos.DocumentoId));

        resolucion.EsExitoso.Should().BeTrue();
        renovacion.EsExitoso.Should().BeTrue();
        await ComprobarAsync(arnes, async contexto =>
        {
            (await contexto.Trabajadores.AnyAsync(t => t.Id == datos.TrabajadorId)).Should().BeFalse();
            (await contexto.Documentos.SingleAsync(d => d.Id == datos.DocumentoId)).SustituidoEnUtc.Should().NotBeNull();
        });
    }

    [Fact]
    public async Task Otro_Tenant_no_encuentra_la_deteccion_ni_la_cambia()
    {
        await using var arnes = await CrearArnesAsync();
        var datos = await SembrarAsync(arnes);

        _tenant.TenantId = Guid.NewGuid();
        await ComprobarAsync(arnes, async contexto =>
            (await ResolverAusenteAsync(contexto, datos.AusenteId, desactivar: true)).Error.Codigo.Should().Be("Deteccion.NoEncontrada"));

        _tenant.TenantId = _tenantPropietario;
        await ComprobarAsync(arnes, async contexto =>
        {
            (await contexto.Trabajadores.AnyAsync(t => t.Id == datos.TrabajadorId)).Should().BeTrue();
            (await contexto.DeteccionesTrabajador.AnyAsync(d => d.Resuelta)).Should().BeFalse();
        });
    }

    /// <summary>La primera escribe y no confirma hasta comprobar que la segunda, ya empezada, la espera.</summary>
    private static async Task<(Result Primera, Result Segunda)> SolaparAsync(ArnesDeArranqueRuntime arnes,
        Func<CaeManagerDbContext, Task<Result>> primera, Func<CaeManagerDbContext, Task<Result>> segunda)
    {
        var escrita = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enCurso = Task.Run(async () =>
        {
            await using var scope = arnes.Servicios.CreateAsyncScope();
            var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            return await new TransaccionDeComando(contexto).EjecutarAsync(async _ =>
            {
                var resultado = await primera(contexto);
                escrita.TrySetResult();
                await confirmar.Task;
                return resultado;
            });
        });

        // Si la primera falla antes de escribir, que lo diga la prueba en vez de colgarse.
        if (await Task.WhenAny(escrita.Task, enCurso) == enCurso)
            await enCurso;

        var otra = Task.Run(async () =>
        {
            await using var scope = arnes.Servicios.CreateAsyncScope();
            return await segunda(scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>());
        });
        var espera = await EsperaUnBloqueoAsync(arnes, otra);

        confirmar.TrySetResult();
        var resultados = (await enCurso.WaitAsync(Limite), await otra.WaitAsync(Limite));
        espera.Should().BeTrue("la segunda no puede acabar mientras la primera está sin confirmar");
        return resultados;
    }

    /// <summary>Si PostgreSQL tiene la segunda parada en un bloqueo; false si acaba antes o no llega a pararse.</summary>
    private static async Task<bool> EsperaUnBloqueoAsync(ArnesDeArranqueRuntime arnes, Task segunda)
    {
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        for (var reloj = Stopwatch.StartNew(); reloj.Elapsed < Limite && !segunda.IsCompleted; await Task.Delay(50))
        {
            if (await contexto.Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() "
                    + "AND usename = 'cae_app_runtime' AND wait_event_type = 'Lock'").SingleAsync() > 0)
                return true;
        }

        return false;
    }

    private static async Task<Result> ResolverAusenteAsync(CaeManagerDbContext contexto, Guid deteccionId, bool desactivar) =>
        await new ResolverDeteccionAusenteCommandHandler(
                new DeteccionTrabajadorRepository(contexto), new TrabajadorRepository(contexto), new AsignacionRepository(contexto),
                new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(contexto)), new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid()), new TransaccionDeComando(contexto), contexto,
                new CandadoTrabajador(contexto))
            .Handle(new ResolverDeteccionAusenteCommand(deteccionId, desactivar), CancellationToken.None);

    private static Task<Result> ResolverNuevoAsync(CaeManagerDbContext contexto, Guid deteccionId, bool crear) =>
        new ResolverDeteccionNuevoCommandHandler(
                new DeteccionTrabajadorRepository(contexto), new TrabajadorRepository(contexto), new AlcanceDatosServiceFalso(),
                new TransaccionDeComando(contexto), contexto)
            .Handle(new ResolverDeteccionNuevoCommand(deteccionId, crear), CancellationToken.None);

    /// <summary>Como <c>RenovarDocumentoCommand</c> con archivo nuevo: crea el Documento nuevo y manda este al historial.</summary>
    private static async Task<Result> RenovarAsync(CaeManagerDbContext contexto, Guid documentoId)
    {
        var anterior = await contexto.Documentos.SingleAsync(d => d.Id == documentoId);
        var nuevo = anterior.NuevoDelMismoTitular(
            DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "renovado.pdf", null, AutorVersionDocumento.Desconocido);
        contexto.Documentos.Add(nuevo);
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
        return Result.Exito();
    }

    private static async Task ComprobarAsync(ArnesDeArranqueRuntime arnes, Func<CaeManagerDbContext, Task> comprobacion)
    {
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync())
            .Should().Be("cae_app_runtime");
        await comprobacion(contexto);
    }

    private Task<ArnesDeArranqueRuntime> CrearArnesAsync() =>
        ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, tenantActualPersonalizado: _tenant);

    private sealed record Datos(Guid DocumentoId, Guid TrabajadorId, Guid AusenteId, Guid NuevoId);

    private async Task<Datos> SembrarAsync(ArnesDeArranqueRuntime arnes)
    {
        _tenant.TenantId = _tenantPropietario;
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var empresa = new Empresa("Empresa Runtime S.L.", "B10380186");
        contexto.Empresas.Add(empresa);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Gómez", "12345678Z");
        contexto.Trabajadores.Add(trabajador);
        var tipo = new TipoDocumento("Listado de personal", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Empresa, requerido: RequisitoDocumental.Si);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "original.pdf");
        contexto.Documentos.Add(documento);
        var ausente = DeteccionTrabajador.Ausente(
            documento.Id, empresa.Id, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);
        var nuevo = DeteccionTrabajador.Nuevo(documento.Id, empresa.Id, "Persona", "Nueva", "99999999R");
        contexto.DeteccionesTrabajador.AddRange(ausente, nuevo);
        await contexto.SaveChangesAsync();
        return new Datos(documento.Id, trabajador.Id, ausente.Id, nuevo.Id);
    }
}
