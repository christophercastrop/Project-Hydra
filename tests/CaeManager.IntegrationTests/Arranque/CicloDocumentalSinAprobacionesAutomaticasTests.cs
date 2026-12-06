using CaeManager.Application.Common;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// SP-0b: desde la PR #1817 la IA solo propone y ninguna AprobacionDocumento nace sin una persona
/// (S-C-1). La siembra del ciclo documental creaba cuatro aprobaciones «Automática» que contradecían
/// esa regla en la demo; ahora todas son manuales y las firma el Gestor CAE que aporta quien llama.
/// Este fichero MIDE las dos cosas: ninguna aprobación sembrada es Automatica y las estadísticas del
/// cuadro de mando cuentan cero automáticas sobre la siembra.
/// </summary>
public class CicloDocumentalSinAprobacionesAutomaticasTests
{
    [Fact]
    public async Task La_siembra_del_ciclo_documental_solo_crea_aprobaciones_manuales_del_gestor_sembrado()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = ambito.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();

        var tenantId = await CrearTenantConCatalogoAsync(contexto);

        using (AmbitoTenantExplicito.Establecer(tenantId))
        {
            await roleManager.CreateAsync(new IdentityRole<Guid>(Roles.GestorCae));
            var gestor = new ApplicationUser
            {
                UserName = "gestor.ciclo@caemanager.local",
                Email = "gestor.ciclo@caemanager.local",
                NombreCompleto = "Gestor de prueba",
                EmailConfirmed = true,
                TenantId = tenantId,
            };
            (await userManager.CreateAsync(gestor, "Prueba#2026Segura")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(gestor, Roles.GestorCae);

            var empresa = new Empresa("Empresa base para el ciclo documental");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajadores = new List<Trabajador>();
            for (var numero = 1; numero <= 12; numero++)
            {
                var trabajador = Trabajador.DeEmpresa(empresa.Id, "Nombre", $"Apellido {numero:D2}", GenerarDniValido(numero));
                trabajadores.Add(trabajador);
                contexto.Trabajadores.Add(trabajador);
            }
            await contexto.SaveChangesAsync();

            var tipoEpi = await contexto.TiposDocumento.SingleAsync(t => t.Nombre == "Entrega de EPI");
            var hoy = DiaDeNegocio.Hoy();
            contexto.Documentos.AddRange(trabajadores
                .Select(t => Documento.DeTrabajador(t.Id, tipoEpi.Id, hoy.AddMonths(-1), VigenciaDocumento.VenceEl(hoy.AddMonths(11)))));
            await contexto.SaveChangesAsync();

            await CicloDocumentalDatosPruebaSeeder.SembrarEnTenantActualAsync(
                contexto, gestor, incluirAcreditaciones: false, NullLogger.Instance, CancellationToken.None);

            var aprobaciones = await contexto.AprobacionesDocumento.ToListAsync();
            aprobaciones.Should().HaveCount(6, "MEDIDO: las dos resueltas en revisión IA y las cuatro que antes eran automáticas");
            aprobaciones.Should().NotContain(a => a.Tipo == TipoAprobacionDocumento.Automatica,
                "la IA solo propone (S-C-1, PR #1817): ninguna aprobación sembrada nace sin persona");
            aprobaciones.Should().OnlyContain(a => a.Tipo == TipoAprobacionDocumento.Manual && a.UsuarioId == gestor.Id,
                "cada aprobación sembrada la firma el Gestor CAE que aporta quien llama, no un usuario inventado");

            var handler = new ObtenerEstadisticasAprobacionDocumentoQueryHandler(contexto, new AlcanceDatosServiceFalso());
            var estadisticas = await handler.Handle(new ObtenerEstadisticasAprobacionDocumentoQuery(), CancellationToken.None);

            estadisticas.Automaticas.Should().Be(0, "MEDIDO: sobre la siembra, el cuadro de mando no cuenta ninguna automática");
            estadisticas.Manuales.Should().Be(6);
        }
    }

    private static string GenerarDniValido(int numero)
    {
        const string letras = "TRWAGMYFPDXBNJZSQVHLCKE";
        return $"{numero:D8}{letras[numero % 23]}";
    }

    private static async Task<Guid> CrearTenantConCatalogoAsync(CaeManagerDbContext contexto)
    {
        var tenant = new Tenant($"Tenant ciclo documental {Guid.NewGuid():N}");
        using (AmbitoTenantExplicito.Establecer(tenant.Id))
        {
            contexto.Tenants.Add(tenant);
            contexto.ParametrosSistema.Add(new ParametroSistema(
                ParametroSistemaSeedData.UmbralAmbarDias, ParametroSistemaSeedData.UmbralRojoDias));
            contexto.TiposDocumento.AddRange(TipoDocumentoSeedData.CrearCopiasParaTenant());
            await contexto.SaveChangesAsync();
        }

        return tenant.Id;
    }
}
