using Microsoft.Extensions.Options;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.VolverAAnalizarListado;
using CaeManager.Application.Trabajadores.Queries.ObtenerAnalisisFallidosPorEmpresa;
using CaeManager.Application.DocumentosIa;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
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
/// Volver a pedir un análisis fallido con <c>cae_app_runtime</c> y RLS. Solo la base real demuestra que dos peticiones a la
/// vez dejan una sola, y que un circuito con el trabajo ya leído ve lo que el procesador hizo después.
/// </summary>
public class VolverAAnalizarListadoBajoRuntimeTests
{
    private static readonly Guid QuienLoPide = Guid.NewGuid();

    [Fact]
    public async Task Dos_peticiones_a_la_vez_dejan_un_solo_analisis_en_la_cola()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        await using var arnes = await CrearArnesAsync(tenant);
        var (_, documentoId) = await SembrarFallidoAsync(arnes);

        await using var uno = arnes.Servicios.CreateAsyncScope();
        await using var otro = arnes.Servicios.CreateAsyncScope();
        var contextoOtro = otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var leidoAntes = (await new TrabajoAnalisisDocumentoRepository(contextoOtro)
            .ObtenerPorDocumentosAsync([documentoId], TipoAnalisisDocumento.DeteccionTrabajadores)).Single();

        (await PedirAsync(uno, tenant, documentoId)).EsExitoso.Should().BeTrue();
        leidoAntes.VolverAPedir(Guid.NewGuid());
        await contextoOtro.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        await using var lectura = arnes.Servicios.CreateAsyncScope();
        var contexto = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var trabajo = await contexto.TrabajosAnalisisDocumento.SingleAsync();
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.UsuarioSolicitanteId.Should().Be(QuienLoPide);
    }

    [Fact]
    public async Task El_mismo_circuito_ve_que_volvio_a_fallar_y_puede_pedirlo_otra_vez()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        await using var arnes = await CrearArnesAsync(tenant);
        var (empresaId, documentoId) = await SembrarFallidoAsync(arnes);
        await using var circuito = arnes.Servicios.CreateAsyncScope();

        (await FallidosAsync(circuito, empresaId)).Should().ContainSingle().Which.SePuedeRepetir.Should().BeTrue();
        (await PedirAsync(circuito, tenant, documentoId)).EsExitoso.Should().BeTrue();
        (await FallidosAsync(circuito, empresaId)).Should().BeEmpty();
        (await PedirAsync(circuito, tenant, documentoId)).Error.Codigo.Should().Be("AnalisisPersonal.EnMarcha");

        await using (var procesador = arnes.Servicios.CreateAsyncScope())
        {
            var contexto = procesador.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            Agotar(await contexto.TrabajosAnalisisDocumento.SingleAsync());
            await contexto.SaveChangesAsync();
        }

        (await FallidosAsync(circuito, empresaId)).Should().ContainSingle();
        (await PedirAsync(circuito, tenant, documentoId)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task El_circuito_que_ya_tenia_el_listado_ve_que_otra_persona_lo_renovo()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        await using var arnes = await CrearArnesAsync(tenant);
        var (empresaId, documentoId) = await SembrarFallidoAsync(arnes);
        await using var circuito = arnes.Servicios.CreateAsyncScope();
        var cargado = await circuito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Documentos.SingleAsync(d => d.Id == documentoId);

        await using (var otraPersona = arnes.Servicios.CreateAsyncScope())
        {
            var contexto = otraPersona.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var anterior = await contexto.Documentos.SingleAsync(d => d.Id == documentoId);
            var nuevo = Documento.DeEmpresa(empresaId, anterior.TipoDocumentoId, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "nuevo.pdf");
            contexto.Add(nuevo);
            anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        DocumentoOperativo.Es(cargado).Should().BeTrue("el circuito conserva la lectura anterior");
        (await PedirAsync(circuito, tenant, documentoId)).Error.Codigo.Should().Be(DocumentoEnHistorial.Codigo);
        (await FallidosAsync(circuito, empresaId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Con_las_lecturas_del_Documento_agotadas_no_se_encola()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        await using var arnes = await CrearArnesAsync(tenant);
        var (_, documentoId) = await SembrarFallidoAsync(arnes);
        await using var circuito = arnes.Servicios.CreateAsyncScope();
        var reservas = circuito.ServiceProvider.GetRequiredService<IReservaLecturasIa>();
        for (var i = 0; i < LimitesLecturasIaOptions.MaximoPorDocumento; i++)
            (await reservas.ReservarAsync(new string('a', 64), "Listado de personal", documentoId)).EsExitoso.Should().BeTrue();

        (await PedirAsync(circuito, tenant, documentoId)).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoDocumento);

        (await circuito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().TrabajosAnalisisDocumento.AsNoTracking().SingleAsync())
            .Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido);
    }

    private static Task<ArnesDeArranqueRuntime> CrearArnesAsync(TenantActualAmbiental tenant) =>
        ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, tenantActualPersonalizado: tenant, serviciosAdicionales: s =>
        {
            s.AddSingleton(Options.Create(new LimitesLecturasIaOptions()));
            s.AddSingleton<AvisosTopeLecturasIa>();
            s.AddScoped<IReservaLecturasIa, ReservaLecturasIa>();
        });

    private static async Task<(Guid EmpresaId, Guid DocumentoId)> SembrarFallidoAsync(ArnesDeArranqueRuntime arnes)
    {
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var empresa = new Empresa("Empresa Runtime S.L.", "B10380186");
        var tipo = new TipoDocumento("Listado de personal", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Empresa, requerido: RequisitoDocumental.Si);
        contexto.AddRange(empresa, tipo);
        await contexto.SaveChangesAsync();

        // Después de crearlo: al insertar un Tipo sin clasificar, la base apaga la lectura con IA.
        tipo.EstablecerLecturaIaActiva(true);
        tipo.EstablecerDeteccionTrabajadoresActiva(true);
        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "listado.pdf");
        contexto.Add(documento);
        await contexto.SaveChangesAsync();

        contexto.Add(Agotar(new TrabajoAnalisisDocumento(documento.Id, Guid.NewGuid(), TipoAnalisisDocumento.DeteccionTrabajadores)));
        await contexto.SaveChangesAsync();
        return (empresa.Id, documento.Id);
    }

    private static TrabajoAnalisisDocumento Agotar(TrabajoAnalisisDocumento trabajo)
    {
        while (trabajo.Estado != EstadoTrabajoAnalisisDocumento.Fallido)
            trabajo.RegistrarFallo("InvalidOperationException");
        return trabajo;
    }

    private static Task<Result> PedirAsync(AsyncServiceScope scope, TenantActualAmbiental tenant, Guid documentoId)
    {
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        return new VolverAAnalizarListadoCommandHandler(
                new DocumentoRepository(contexto), new TrabajoAnalisisDocumentoRepository(contexto), new AlcanceDatosServiceFalso(),
                contexto, contexto, contexto, new IaHabilitada(),
                scope.ServiceProvider.GetRequiredService<IReservaLecturasIa>(), tenant, new CurrentUserServiceFalso(QuienLoPide), contexto)
            .Handle(new VolverAAnalizarListadoCommand(documentoId), CancellationToken.None);
    }

    private static async Task<IReadOnlyList<AnalisisFallidoDto>> FallidosAsync(AsyncServiceScope scope, Guid empresaId)
    {
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        return (await new ObtenerAnalisisFallidosPorEmpresaQueryHandler(
                contexto, contexto, new TrabajoAnalisisDocumentoRepository(contexto), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerAnalisisFallidosPorEmpresaQuery(empresaId), CancellationToken.None)).Valor;
    }

    private sealed class IaHabilitada : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
