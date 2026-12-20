using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El contexto de datos vive lo que el circuito. Si otra persona cambia lo que exige un Centro mientras tanto, la lectura
/// siguiente del mismo circuito tiene que verlo: con las filas rastreadas como entidades volvían los valores de la primera
/// vez y la Visita seguía dando por listo al Trabajador. Vive aquí porque necesita el <see cref="CaeManagerDbContext"/> real.
/// </summary>
public class ExigenciasDeVisitaCambiadasDesdeOtroCircuitoTests : IAsyncLifetime
{
    // Sin claves ajenas: solo se crean las tablas que lee la regla.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly CentroDeLaVisita _centro = new(Guid.NewGuid(), Guid.NewGuid(), RequiereGestionCae: true);
    private readonly Guid _trabajador = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usa una restricción de Documentos; es de PostgreSQL.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "TiposDocumento", "TiposDocumentoCentros", "Documentos" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await contexto.Database.ExecuteSqlRawAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    [Fact]
    public async Task Si_otro_circuito_pasa_a_exigir_un_Tipo_excluido_la_lectura_siguiente_lo_echa_en_falta()
    {
        var tipo = await SembrarAsync(incluido: false, conDocumento: false);
        await using var circuito = CrearContexto();
        (await SeccionAsync(circuito)).PeorEstado.Should().Be(EstadoDocumento.Vigente, "control: excluido, no se exige");

        await CambiarDesdeOtroCircuitoAsync(tipo, incluido: true, periodicidadMeses: null);

        (await SeccionAsync(circuito)).PeorEstado.Should().Be(EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Si_otro_circuito_acorta_la_periodicidad_la_lectura_siguiente_cambia_la_cobertura()
    {
        var tipo = await SembrarAsync(incluido: true, conDocumento: true);
        await using var circuito = CrearContexto();
        (await SeccionAsync(circuito)).Documentos.Should().ContainSingle().Which.Cobertura.Should().Be(CoberturaDeVisita.Cubierto);

        await CambiarDesdeOtroCircuitoAsync(tipo, incluido: true, periodicidadMeses: 6);

        (await SeccionAsync(circuito)).Documentos.Should().ContainSingle().Which.Cobertura.Should().Be(CoberturaDeVisita.VenceAntes);
    }

    private async Task<SeccionDocumentacionDto> SeccionAsync(CaeManagerDbContext contexto)
    {
        var exigida = await DocumentacionExigidaEnVisita.CargarAsync(
            contexto, contexto, [_centro.Id], [_centro.EmpresaId], [_trabajador], DiaDeNegocio.Hoy(), new ParametroSistema(30, 15), CancellationToken.None);
        return exigida.DeTrabajador(_centro, _trabajador, TipoContratacion.CuentaAjena, DiaDeNegocio.Hoy().AddDays(3));
    }

    private async Task<Guid> SembrarAsync(bool incluido, bool conDocumento)
    {
        await using var contexto = CrearContexto();
        var tipo = new TipoDocumento("Formación", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        contexto.TiposDocumento.Add(tipo);
        contexto.TiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, _centro.Id, incluido));
        if (conDocumento)
            contexto.Documentos.Add(Documento.DeTrabajador(
                _trabajador, tipo.Id, DiaDeNegocio.Hoy().AddMonths(-8), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddMonths(4))));
        await contexto.SaveChangesAsync();
        return tipo.Id;
    }

    private async Task CambiarDesdeOtroCircuitoAsync(Guid tipoId, bool incluido, int? periodicidadMeses)
    {
        await using var otro = CrearContexto();
        var fila = await otro.TiposDocumentoCentros.SingleAsync(tc => tc.TipoDocumentoId == tipoId);
        fila.Actualizar(incluido, periodicidadMeses, fila.BloqueaAcceso, archivoUrl: null, nombreArchivoOriginal: null, toleranciaDias: null);
        await otro.SaveChangesAsync();
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion).AddInterceptors(new TenantSelladoInterceptor(tenant)).Options,
            new EphemeralDataProtectionProvider(), tenant);
    }
}
