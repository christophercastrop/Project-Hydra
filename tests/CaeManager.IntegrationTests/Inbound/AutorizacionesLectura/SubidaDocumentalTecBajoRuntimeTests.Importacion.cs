using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Trabajadores;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests
{
    private sealed class AntesDelPrimerTrabajador(Func<Task> intercalar) : SaveChangesInterceptor
    {
        public bool Intercalado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Intercalado && eventData.Context!.ChangeTracker.Entries<Trabajador>().Any(e => e.State == EntityState.Added))
            {
                Intercalado = true;
                await intercalar();
            }
            return result;
        }
    }

    [Fact]
    public async Task Importar_trabajadores_Tec_si_otra_sesion_se_adelanta_no_reintenta_la_fila_en_el_siguiente_guardado()
    {
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var propia = new Empresa("Montajes Norte", "B10380194");
        await using (var origen = Runtime(Tec))
        {
            origen.Empresas.Add(propia);
            await origen.SaveChangesAsync();
        }
        var carrera = new AntesDelPrimerTrabajador(async () =>
        {
            await using var rival = Runtime(Tec);
            rival.Trabajadores.Add(Trabajador.DeEmpresa(propia.Id, "Primera", "Vidal", "12345678Z"));
            await rival.SaveChangesAsync();
        });
        await using var proveedor = Aplicacion(Tec, servicios =>
            servicios.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(carrera)));
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        var resultado = await emisor.Send(new ImportarTrabajadoresTecCommand(propia.Id, [
            new(2, "Segunda", "Vidal", "12.345.678-Z", "Cuenta ajena"),
            new(3, "Eva", "Sanz", "00000001R", "Autónomo")
        ], Ejecutar: true));

        carrera.Intercalado.Should().BeTrue();
        resultado.Valor.Filas.Select(f => f.Resultado).Should().Equal(ResultadoAltaTrabajadorTec.YaExiste, ResultadoAltaTrabajadorTec.Creada);
        resultado.Valor.Filas[0].TrabajadorCreadoId.Should().BeNull();
        await using var lectura = Runtime(Tec);
        (await lectura.Trabajadores.Select(t => t.Nombre).ToListAsync()).Should().BeEquivalentTo(["Primera", "Eva"]);
    }

    [Fact]
    public async Task Importar_trabajadores_Tec_revalida_filas_sin_asignar_ni_actualizar_fichas()
    {
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var propia = new Empresa("Montajes Norte", "B10380194");
        await using (var origen = Runtime(Tec))
        {
            origen.Empresas.Add(propia);
            await origen.SaveChangesAsync();
            var retirada = Trabajador.DeEmpresa(propia.Id, "Luis", "Vidal", "00000002W");
            origen.Trabajadores.Add(retirada);
            await origen.SaveChangesAsync();
            retirada.MarcarComoEliminado(Tec.Usuario);
            await origen.SaveChangesAsync();
        }

        await using var proveedor = Aplicacion(Tec);
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        var previa = new ImportarTrabajadoresTecCommand(propia.Id, [
            new(2, "Ana", "Vidal", "12.345.678-Z", "Cuenta ajena"),
            new(3, "Otra", "Persona", "12345678Z", "Voluntario"),
            new(4, "Luis", "Vidal", "12345678A", "Autónomo"),
            new(5, "Luis", "Vidal", "00000002W", "Autónomo"),
            new(6, "Eva", "Sanz", "00000001R", "Autónomo"),
            new(7, "Luis", "Sanz", "00000000T", null)
        ]);
        var ajena = await emisor.Send(previa with { EmpresaPropiaId = Guid.NewGuid(), Ejecutar = true });
        ajena.Error.Should().Be(ImportarTrabajadoresTecCommandHandler.EmpresaNoDisponible);
        var resultado = await emisor.Send(previa);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        resultado.Valor.Filas.Select(f => f.Resultado).Should().Equal(ResultadoAltaTrabajadorTec.Preparada,
            ResultadoAltaTrabajadorTec.Repetida, ResultadoAltaTrabajadorTec.Invalida, ResultadoAltaTrabajadorTec.YaExiste,
            ResultadoAltaTrabajadorTec.Preparada,
            ResultadoAltaTrabajadorTec.Invalida);
        await using var lectura = Runtime(Tec);
        (await lectura.Trabajadores.AnyAsync()).Should().BeFalse();
        var alta = previa with { Ejecutar = true };
        var ejecucion = await emisor.Send(alta);
        ejecucion.EsExitoso.Should().BeTrue(ejecucion.EsFallido ? ejecucion.Error.Codigo : "");
        ejecucion.Valor.Filas.Where(f => f.Resultado == ResultadoAltaTrabajadorTec.Creada)
            .Select(f => f.Fila).Should().Equal(2, 6);
        var repeticion = await emisor.Send(alta);
        repeticion.Valor.Filas.Count(f => f.Resultado == ResultadoAltaTrabajadorTec.YaExiste).Should().Be(3);
        var personas = await lectura.Trabajadores.AsNoTracking().ToListAsync();
        personas.Should().HaveCount(2).And.OnlyContain(t => t.EmpresaId == propia.Id);
        personas.Single(t => t.Dni == "12345678Z").Nombre.Should().Be("Ana");
        personas.Single(t => t.Dni == "00000001R").TipoContratacion.Should().Be(TipoContratacion.Autonomo);
        (await lectura.AsignacionesTrabajadorContratoAcceso.AnyAsync()).Should().BeFalse();
    }
}
