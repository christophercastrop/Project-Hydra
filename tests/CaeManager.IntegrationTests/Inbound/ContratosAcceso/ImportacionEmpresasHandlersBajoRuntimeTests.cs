using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.Inbound.Importacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Plataforma;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Services;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public class ImportacionEmpresasRolBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_la_degradacion_confirmada_de_Coordinador_CAE_a_Gestor_CAE_corta_el_lote(bool confirmar)
    {
        var id = await datos.CrearCuentaAsync(datos.X, Roles.CoordinadorCae);
        var sesion = new ServerAuthenticationStateProvider();
        sesion.SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, id.ToString()),
            new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, datos.X.Id.ToString()),
            new Claim(ClaimTypes.Role, Roles.CoordinadorCae)
        ], "Prueba")))));
        var seleccion = new EscenarioInbound.SinSeleccion();
        await using var serviciosSesion = new ServiceCollection().BuildServiceProvider();
        var usuario = new CurrentUserService(sesion, new HttpContextAccessor(), seleccion, serviciosSesion);
        await using var db = datos.Runtime(datos.X, usuario);
        var tenant = new TenantActualAmbiental { TenantId = datos.X.Id };
        var privilegiada = new SesionPrivilegiadaActual(db, seleccion, usuario);
        var escritura = new AutorizacionEscrituraEfectiva(usuario, privilegiada, tenant);
        var autorizacion = new AutorizacionInbound(usuario);
        var cartera = new AlcanceDatosService(db, usuario, tenant, privilegiada);
        await using var proveedor = ImportacionEmpresasHandlersBajoRuntimeTests.CrearProveedor(
            db, tenant, usuario, autorizacion, escritura, cartera);
        using var ambito = proveedor.CreateScope();
        var sender = ambito.ServiceProvider.GetRequiredService<ISender>();

        // SHARE deja pasar las lecturas y detiene el INSERT de la primera fila, ya autorizada.
        await using var cambio = datos.Runtime(datos.X);
        var cadena = cambio.Database.GetConnectionString()!;
        await using var tx = await cambio.Database.BeginTransactionAsync();
        await cambio.Database.ExecuteSqlRawAsync("""LOCK TABLE public."Empresas" IN SHARE MODE""");
        var pid = ((NpgsqlConnection)cambio.Database.GetDbConnection()).ProcessID;
        var gestor = await cambio.Roles.SingleAsync(r => r.Name == Roles.GestorCae);
        cambio.UserRoles.Remove(await cambio.UserRoles.SingleAsync(r => r.UserId == id));
        cambio.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = gestor.Id });
        await cambio.SaveChangesAsync();

        var primero = confirmar ? "B10380186" : "B10380194";
        var segundo = confirmar ? "B10380236" : "B10380244";
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var lote = sender.Send(new ImportarEmpresasContratistasCommand(
            [new(2, primero, $"Montajes {primero}", "43.21", "No tiene SPA"), new(3, segundo, $"Obras {segundo}", "43.21", "No tiene SPA")]), plazo.Token);
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(cadena, pid, lote, "la primera alta espera al cambio de rol");
        }
        finally
        {
            if (confirmar)
                await tx.CommitAsync();
            else
                await tx.RollbackAsync();
        }

        var resultado = await lote;
        (await usuario.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae, "la sesión conserva el rol inicial");
        await using var lectura = datos.Runtime(datos.X);
        (await new LecturaCuentaPropia(lectura).LeerRolAsync(id)).Should().Be(confirmar ? Roles.GestorCae : Roles.CoordinadorCae);
        (await lectura.Empresas.AnyAsync(e => e.Cif == primero)).Should().BeTrue();
        (await lectura.Empresas.AnyAsync(e => e.Cif == segundo)).Should().Be(!confirmar);
        if (confirmar)
            resultado.Error.Should().Be(ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva);
        else
            resultado.Valor.Creadas.Should().Be(2);
    }
}

public class ImportacionEmpresasHandlersBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    private const string Cif = "B10380194";

    [Fact]
    public async Task Importar_un_CIF_de_otro_Tenant_no_reutiliza_ni_revela_su_Empresa()
    {
        const string nombreY = "Excavaciones Ebro S.L.";
        const string nombreX = "Montajes Moncayo S.L.";
        var deY = await ImportarAsync(datos.Y, nombreY);
        deY.Creadas.Should().Be(1);
        var idY = await ComprobarEmpresaAsync(datos.Y, nombreY);
        deY.Filas.Should().ContainSingle().Which.EmpresaId.Should().Be(idY);

        var deX = await ImportarAsync(datos.X, nombreX);
        (deX.Creadas, deX.Reutilizadas, deX.Rechazadas).Should().Be((1, 0, 0));
        var idX = await ComprobarEmpresaAsync(datos.X, nombreX);
        idX.Should().NotBe(idY);
        deX.Filas.Should().ContainSingle().Which.Should().Be(
            new FilaImportadaEmpresaContratista(2, Cif, ResultadoFilaEmpresaContratista.Creada, idX, null));

        var repetida = await ImportarAsync(datos.X, "Otra razón social S.L.");
        var repetidaCsv = await ImportarAsync(datos.X, "Otra razón social S.L.", desdeCsv: true);
        repetidaCsv.Filas.Should().Equal(repetida.Filas);
        repetida.Filas.Should().ContainSingle().Which.Should().Be(
            new FilaImportadaEmpresaContratista(2, Cif, ResultadoFilaEmpresaContratista.Reutilizada, idX, null));
        (await ComprobarEmpresaAsync(datos.X, nombreX)).Should().Be(idX);
        (await ComprobarEmpresaAsync(datos.Y, nombreY)).Should().Be(idY);
    }

    private async Task<Guid> ComprobarEmpresaAsync(Tenant tenant, string nombre)
    {
        await using var contexto = datos.Runtime(tenant);
        var empresa = await contexto.Empresas.IgnoreQueryFilters().SingleAsync();
        empresa.TenantId.Should().Be(tenant.Id);
        empresa.Cif.Should().Be(Cif);
        empresa.Cnae.Should().Be("43.21");
        empresa.OrganizacionSpa.Should().Be("No tiene SPA");
        empresa.RazonSocial.Should().Be(nombre);
        empresa.EsPropia.Should().BeFalse();
        return empresa.Id;
    }

    private async Task<InformeImportacionEmpresasContratistas> ImportarAsync(Tenant tenant, string nombre, bool desdeCsv = false)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.Worksheets.Add("Empresas");
        hoja.Cell(1, 1).Value = "CIF";
        hoja.Cell(1, 2).Value = "Razón social";
        hoja.Cell(2, 1).Value = Cif;
        hoja.Cell(2, 2).Value = nombre;
        hoja.Cell(1, 3).Value = "CNAE";
        hoja.Cell(1, 4).Value = "Organización SPA";
        hoja.Cell(2, 3).Value = "43.21";
        hoja.Cell(2, 4).Value = "No tiene SPA";
        using var contenido = new MemoryStream();
        libro.SaveAs(contenido);
        contenido.Position = 0;
        var archivo = new FormFile(contenido, 0, contenido.Length, "archivo", "empresas.xlsx");

        await using var contexto = datos.Runtime(tenant);
        var usuario = datos.Administrador(tenant);
        var autorizacion = new AutorizacionInbound(usuario);
        var escritura = new AutorizacionEscrituraEfectivaFalsa();
        var actual = new TenantActualAmbiental { TenantId = tenant.Id };
        await using var servicios = CrearProveedor(contexto, actual, usuario, autorizacion, escritura, new AlcanceDatosServiceFalso());
        using var ambito = servicios.CreateScope();
        var proveedor = ambito.ServiceProvider;
        if (desdeCsv)
        {
            var filas = LectorEmpresasContratistasCsv.Leer(System.Text.Encoding.UTF8.GetBytes($"CIF;Razón social;CNAE;Organización SPA\n{Cif};{nombre};43.21;No tiene SPA"), ';');
            var resultado = await proveedor.GetRequiredService<IMediator>().Send(new ImportarEmpresasContratistasCommand(filas));
            resultado.EsExitoso.Should().BeTrue();
            return resultado.Valor!;
        }
        using var limitador = new LimitadorAnalisisImportacion(
            Options.Create(new OpcionesLimitesImportacion { AnalisisConcurrentes = 1, EsperaSegundos = 0 }));
        var respuesta = await ImportacionEmpresasContratistasEndpoints.ImportarAsync(
            archivo, new ClosedXmlLectorEmpresasContratistas(), proveedor.GetRequiredService<IMediator>(),
            actual, usuario, autorizacion, escritura, limitador,
            proveedor.GetRequiredService<IStringLocalizer<TextosImportacionEmpresasContratistas>>(), default);

        return respuesta.Should().BeOfType<Ok<InformeImportacionEmpresasContratistas>>().Which.Value!;
    }

    internal static ServiceProvider CrearProveedor(CaeManagerDbContext db, ITenantActual tenant, ICurrentUserService usuario,
        IAutorizacionInbound autorizacion, IAutorizacionEscrituraEfectiva escritura, IAlcanceDatosService cartera)
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddLocalization();
        servicios.AddSingleton(db);
        servicios.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<CaeManagerDbContext>();
        servicios.AddSingleton(usuario);
        servicios.AddSingleton(autorizacion);
        servicios.AddSingleton(escritura);
        servicios.AddScoped<PuertaAccesoDatos>();
        servicios.AddScoped<IDirectorioUsuariosService>(sp => new DirectorioUsuariosTenant(
            sp.GetRequiredService<UserManager<ApplicationUser>>(), db, tenant, sp.GetRequiredService<PuertaAccesoDatos>(), db, usuario));
        if (cartera is IInvalidadorAlcance invalidador)
            servicios.AddSingleton(invalidador);
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<ImportarEmpresasContratistasCommand>());
        servicios.AddSingleton<IRequestHandler<DarDeAltaEmpresaContratistaCommand, Result<EmpresaContratistaDadaDeAlta>>>(
            new DarDeAltaEmpresaContratistaCommandHandler(new EmpresaRepository(db), db, autorizacion, db, db, cartera, usuario));
        return servicios.BuildServiceProvider();
    }
}
