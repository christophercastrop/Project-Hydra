using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Commands.EliminarEmpresas;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontratas;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CancelarVisitas;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    private static async Task<LimiteEmpresaPropia> LimiteI2Async(Sesion s)
    {
        var actual = new TenantActualAmbiental { TenantId = await s.Usuario.ObtenerTenantOrigenIdAsync() };
        return new LimiteEmpresaPropia(s.Db, actual, new AlertaOperativaInerte(),
            new CandadoEmpresaPropia(s.Db, new TransaccionDeComando(s.Db), actual));
    }

    private static EvaluadorExpedienteVisitaService EvaluadorI2(Sesion s) =>
        new(s.Db, s.Db, s.Db, s.Db,
            new EvaluacionDeAccesoPorCentroService(s.Db, s.Db, s.Db, s.Db, s.Db, s.Alcance),
            s.Db, new VisitaRepository(s.Db), s.Db, NullLogger<EvaluadorExpedienteVisitaService>.Instance);

    private async Task LotesI2Async(MuestraI2 propia, Datos otro, HashSet<Type> verificadas)
    {
        var d = propia.Datos;
        await EliminarAsync(propia.CentroSinActividad, new EliminarCentrosCommand([propia.CentroSinActividad.Id]),
            (s, c, lado) => new EliminarCentrosCommandHandler(new CentroRepository(s.Db), new AsignacionRepository(s.Db),
                s.Alcance, s.Db, s.Usuario, new SerializacionAltasAcreditacionEmpresa(s.Db, new TransaccionDeComando(s.Db),
                    new TenantActualAmbiental { TenantId = lado.TenantId }), s.Alcance).Handle(c, default));
        await EliminarAsync(propia.ContraparteSinActividad, new EliminarEmpresasCommand([propia.ContraparteSinActividad.Id]),
            async (s, c, _) => await new EliminarEmpresasCommandHandler(new EmpresaRepository(s.Db), s.Alcance, s.Db,
                s.Usuario, await LimiteI2Async(s), s.Alcance).Handle(c, default));
        await EliminarAsync(propia.SubcontratadaSinActividad,
            new EliminarSubcontratasCommand([propia.SubcontratadaSinActividad.Id]),
            async (s, c, _) => await new EliminarSubcontratasCommandHandler(new EmpresaRepository(s.Db), s.Alcance, s.Db,
                s.Usuario, await LimiteI2Async(s), s.Alcance).Handle(c, default));

        async Task EliminarAsync<T, TOrden>(T fila, TOrden orden,
            Func<Sesion, TOrden, Datos, Task<Result<ResultadoEliminacionLoteDto>>> enviar)
            where T : EntidadBase where TOrden : ICommandBase
        {
            foreach (var lado in new[] { otro, d })
            {
                var permitido = lado.TenantId == d.TenantId;
                await using var s = Abrir(lado);
                var resultado = await enviar(s, orden, lado);
                resultado.EsExitoso.Should().BeTrue();
                resultado.Valor.Eliminados.Should().Be(permitido ? 1 : 0);
                resultado.Valor.Errores.Should().HaveCount(permitido ? 0 : 1);
                resultado.Valor.IdsEliminados.Should().Equal(permitido ? new[] { fila.Id } : Array.Empty<Guid>());
                (await ReleerAsync(d, _ => fila)).EstaEliminado.Should().Be(permitido);
            }
            verificadas.Add(typeof(TOrden));
        }

        var hoy = DiaDeNegocio.Hoy();
        var alta = new CrearAsignacionesCommand([d.Trabajador.Id], [d.Centro.Id], hoy.AddDays(-1));
        var cancelar = new CancelarVisitasCommand([propia.Visita.Id]);
        foreach (var lado in new[] { otro, d })
        {
            var permitido = lado.TenantId == d.TenantId;
            await using (var s = Abrir(lado))
            {
                var resultado = await new CancelarVisitasCommandHandler(new VisitaRepository(s.Db), s.Db, s.Alcance)
                    .Handle(cancelar, default);
                resultado.EsExitoso.Should().BeTrue();
                resultado.Valor.Canceladas.Should().Be(permitido ? 1 : 0);
                resultado.Valor.Recibos.Should().HaveCount(permitido ? 1 : 0);
                resultado.Valor.Errores.Should().HaveCount(permitido ? 0 : 1);
            }
            (await ReleerAsync(d, _ => propia.Visita)).EstaCancelada.Should().Be(permitido);

            await using (var s = Abrir(lado))
            {
                var serializacion = new SerializacionAltasAcreditacionEmpresa(s.Db, new TransaccionDeComando(s.Db),
                    new TenantActualAmbiental { TenantId = lado.TenantId });
                var resultado = await new CrearAsignacionesCommandHandler(new AsignacionRepository(s.Db), s.Db,
                    new AutoridadAsignacionesService(s.Db, s.Usuario, s.Alcance, new SinSesionPrivilegiada()),
                    AltaAcreditacionesDePrueba.Con(s.Db), s.Db, serializacion).Handle(alta, default);
                resultado.EsExitoso.Should().BeTrue();
                resultado.Valor.Creadas.Should().Be(permitido ? 1 : 0);
                resultado.Valor.Errores.Should().HaveCount(permitido ? 0 : 2);
            }
            await using var control = Abrir(d);
            (await control.Db.Asignaciones.CountAsync(a => a.TrabajadorId == d.Trabajador.Id && a.CentroId == d.Centro.Id))
                .Should().Be(permitido ? 1 : 0);
        }
        verificadas.Add(alta.GetType());
        verificadas.Add(cancelar.GetType());

        Guid id;
        await using (var s = Abrir(d))
            id = await s.Db.Asignaciones.Where(a => a.TrabajadorId == d.Trabajador.Id && a.CentroId == d.Centro.Id)
                .Select(a => a.Id).SingleAsync();
        var baja = new DarDeBajaAsignacionesCommand([id], hoy);
        foreach (var lado in new[] { otro, d })
        {
            var permitido = lado.TenantId == d.TenantId;
            await using var s = Abrir(lado);
            var resultado = await new DarDeBajaAsignacionesCommandHandler(new AsignacionRepository(s.Db),
                new AutoridadAsignacionesService(s.Db, s.Usuario, s.Alcance, new SinSesionPrivilegiada()), s.Db)
                .Handle(baja, default);
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.DadasDeBaja.Should().Be(permitido ? 1 : 0);
            resultado.Valor.Errores.Should().HaveCount(permitido ? 0 : 1);
            await using var control = Abrir(d);
            var fila = await control.Db.Asignaciones.IgnoreQueryFilters().SingleAsync(a => a.Id == id);
            fila.FechaBaja.Should().Be(permitido ? hoy : null);
        }
        verificadas.Add(baja.GetType());
    }
}
