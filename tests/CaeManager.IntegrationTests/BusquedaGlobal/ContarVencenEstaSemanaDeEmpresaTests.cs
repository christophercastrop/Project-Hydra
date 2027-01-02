using CaeManager.Application.BusquedaGlobal.Queries.ContarVencenEstaSemana;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.BusquedaGlobal;

/// <summary>
/// «N documentos vencen esta semana» de «Reclamar a {Empresa}» en la paleta, contra PostgreSQL: de hoy al domingo
/// inclusive, Documentos operativos de la Empresa y de sus Trabajadores en cartera; fuera de cartera, null.
/// </summary>
public class ContarVencenEstaSemanaDeEmpresaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    private Guid _empresa;
    private Guid _trabajadorEnCartera;
    private Guid _trabajadorFueraDeCartera;

    public async Task InitializeAsync()
    {
        using var reloj = RelojDePrueba.FijarDia();
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var empresa = new Empresa("Montajes Ebro S.L.", "B12345674");
        var otra = new Empresa("Andamios Delta S.L.");
        contexto.Empresas.AddRange(empresa, otra);
        var tipo = new TipoDocumento("Formación PRL", 12, true, 95, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var enCartera = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "12345678Z");
        var fueraDeCartera = Trabajador.DeEmpresa(empresa.Id, "Luis", "Mora", "87654321X");
        var deOtraEmpresa = Trabajador.DeEmpresa(otra.Id, "Eva", "Sanz", "11111111H");
        contexto.Trabajadores.AddRange(enCartera, fueraDeCartera, deOtraEmpresa);
        await contexto.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        var domingo = hoy.AddDays((7 - (int)hoy.DayOfWeek) % 7);
        var emision = hoy.AddYears(-1);
        Documento DeTrabajador(Guid id, DateOnly vence) =>
            Documento.DeTrabajador(id, tipo.Id, emision, VigenciaDocumento.VenceEl(vence));

        contexto.Documentos.AddRange(
            Documento.DeEmpresa(empresa.Id, tipo.Id, emision, VigenciaDocumento.VenceEl(hoy)), // cuenta: hoy
            DeTrabajador(enCartera.Id, domingo),                                               // cuenta: el domingo
            DeTrabajador(enCartera.Id, hoy.AddDays(-1)),                                      // ya vencido
            DeTrabajador(enCartera.Id, domingo.AddDays(1)),                                   // lunes siguiente
            DeTrabajador(fueraDeCartera.Id, hoy),                                             // fuera de cartera
            DeTrabajador(deOtraEmpresa.Id, hoy),                                              // otra Empresa
            Documento.DeEmpresa(empresa.Id, tipo.Id, emision, VigenciaDocumento.NoCaduca));   // no caduca
        await contexto.SaveChangesAsync();

        _empresa = empresa.Id;
        _trabajadorEnCartera = enCartera.Id;
        _trabajadorFueraDeCartera = fueraDeCartera.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Cuenta_de_hoy_al_domingo_la_empresa_y_sus_trabajadores_en_cartera()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var recuento = await ContarAsync(new AlcanceDatosServiceFalso(
            empresaIds: [_empresa], trabajadorIds: [_trabajadorEnCartera]));

        recuento.Should().Be(2, "hoy (Empresa) y el domingo (Trabajador); ni ayer, ni el lunes, ni fuera de cartera");
    }

    [Fact]
    public async Task El_limite_de_la_semana_es_el_domingo_y_el_lunes_queda_fuera()
    {
        using var reloj = RelojDePrueba.FijarDia();
        // Control: con el Trabajador fuera de cartera también visible suma su documento de hoy; el del lunes
        // siguiente y el de ayer siguen sin contar.
        var recuento = await ContarAsync(new AlcanceDatosServiceFalso(
            empresaIds: [_empresa], trabajadorIds: [_trabajadorEnCartera, _trabajadorFueraDeCartera]));

        recuento.Should().Be(3);
    }

    [Fact]
    public async Task Una_empresa_fuera_de_cartera_no_se_calcula()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var recuento = await ContarAsync(new AlcanceDatosServiceFalso(
            clienteIds: [], empresaIds: [Guid.NewGuid()], subcontrataIds: [], trabajadorIds: [_trabajadorEnCartera]));

        recuento.Should().BeNull("null es «no calculado», no un 0 que confirme que la Empresa existe");
    }

    /// <summary>
    /// Lo que adelanta la periodicidad de un Centro de Trabajo, contra PostgreSQL: la consulta es una unión de una rama por
    /// periodicidad (o una sola, si hay demasiadas) y por sujeto, y solo aquí se comprueba que se traduce. Un documento de Trabajador y
    /// uno de Empresa vencen hoy en el Centro y dentro de un año por su fecha.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task Cuenta_lo_que_vence_antes_en_un_Centro_visible(int otrasPeriodicidades)
    {
        using var reloj = RelojDePrueba.FijarDia();
        const int meses = 48; // Cuatro años justos: devuelve siempre el mismo día.
        var hoy = DiaDeNegocio.Hoy();
        Guid centroId;
        await using (var contexto = CrearContexto())
        {
            var clienteEmpresarial = Empresa.CrearComoCliente("Cliente SA", "B10380186", false, null, null);
            contexto.Empresas.Add(clienteEmpresarial);
            var centro = new Centro(clienteEmpresarial.Id, _empresa, "Planta Norte");
            contexto.Centros.Add(centro);
            var deTrabajador = new TipoDocumento("Aptitud médica", 12, true, 96, AmbitoAplicacion.Trabajador);
            var deEmpresa = new TipoDocumento("Seguro", 12, true, 97, AmbitoAplicacion.Empresa);
            var otros = Enumerable.Range(0, otrasPeriodicidades)
                .Select(i => new TipoDocumento($"Otro {i}", 12, true, 100 + i, AmbitoAplicacion.Trabajador)).ToList();
            contexto.TiposDocumento.AddRange([deTrabajador, deEmpresa, .. otros]);
            await contexto.SaveChangesAsync();

            contexto.Asignaciones.Add(new Asignacion(_trabajadorEnCartera, centro.Id, hoy.AddMonths(-6)));
            contexto.TiposDocumentoCentros.AddRange(
            [
                new TipoDocumentoCentro(deTrabajador.Id, centro.Id, periodicidadEspecialMeses: meses),
                new TipoDocumentoCentro(deEmpresa.Id, centro.Id, periodicidadEspecialMeses: meses),
                .. otros.Select((tipo, i) => new TipoDocumentoCentro(tipo.Id, centro.Id, periodicidadEspecialMeses: i + 1)),
            ]);
            var vigencia = VigenciaDocumento.VenceEl(hoy.AddYears(1));
            contexto.Documentos.AddRange(
                Documento.DeTrabajador(_trabajadorEnCartera, deTrabajador.Id, hoy.AddMonths(-meses), vigencia),
                Documento.DeEmpresa(_empresa, deEmpresa.Id, hoy.AddMonths(-meses), vigencia));
            await contexto.SaveChangesAsync();
            centroId = centro.Id;
        }

        (await ContarAsync(new AlcanceDatosServiceFalso(
            empresaIds: [_empresa], trabajadorIds: [_trabajadorEnCartera], centroIds: [centroId])))
            .Should().Be(4, "los dos de siempre y los dos que adelanta el Centro");
        (await ContarAsync(new AlcanceDatosServiceFalso(
            empresaIds: [_empresa], trabajadorIds: [_trabajadorEnCartera], centroIds: [])))
            .Should().Be(2, "sin ver el Centro, su plazo ni cuenta ni se revela");
    }

    private async Task<int?> ContarAsync(AlcanceDatosServiceFalso alcance)
    {
        await using var contexto = CrearContexto();
        var handler = new ContarVencenEstaSemanaDeEmpresaQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto, alcance);
        return await handler.Handle(new ContarVencenEstaSemanaDeEmpresaQuery(_empresa), CancellationToken.None);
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