using CaeManager.Application.Centros.Commands.GuardarNotaInternaCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Subcontratas.Commands.GuardarNotaInternaSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajadores;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    [Fact]
    public async Task El_alta_del_Trabajador_exige_una_Empresa_del_Tenant_de_la_sesion()
    {
        const string dni = "45678912S";
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Empresa);
        var handler = new CrearTrabajadorCommandHandler(new TrabajadorRepository(s.Db), s.Db,
            new CatalogoTrabajadoresEmpresaRepository(s.Db), s.Alcance, s.Db);
        var alta = new CrearTrabajadorCommand(_ajenos.Empresa.Id, null, "Paula", "Campos", dni, null, null, null);

        var rechazo = await handler.Handle(alta, default);
        rechazo.Error.Codigo.Should().Be("Trabajador.EmpresaNoEncontrada");
        var control = await handler.Handle(alta with { EmpresaId = _propios.Empresa.Id }, default);
        control.EsExitoso.Should().BeTrue();

        await using var lectura = Abrir(_propios);
        var creado = await lectura.Db.Trabajadores.SingleAsync(t => t.Dni == dni);
        creado.Id.Should().Be(control.Valor);
        creado.EmpresaId.Should().Be(_propios.Empresa.Id);
        await using var otra = Abrir(_ajenos);
        (await otra.Db.Trabajadores.IgnoreQueryFilters().AnyAsync(t => t.Dni == dni)).Should().BeFalse();
    }

    [Fact]
    public Task La_baja_del_Trabajador_exige_que_pertenezca_al_Tenant_de_la_sesion() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new EliminarTrabajadorCommandHandler(new TrabajadorRepository(s.Db), new AsignacionRepository(s.Db),
                    new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(s.Db)), s.Alcance, s.Db, s.Usuario,
                    new TransaccionDeComando(s.Db), new CandadoTrabajador(s.Db))
                .Handle(new EliminarTrabajadorCommand(d.Trabajador.Id), default),
            "Trabajador.NoEncontrado", t => t.EstaEliminado.Should().BeTrue());

    [Fact]
    public async Task La_baja_en_lote_solo_elimina_al_Trabajador_propio()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Trabajador);
        var handler = new EliminarTrabajadoresCommandHandler(new TrabajadorRepository(s.Db), new AsignacionRepository(s.Db),
            new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(s.Db)), s.Alcance, s.Db, s.Usuario,
            new TransaccionDeComando(s.Db), new CandadoTrabajador(s.Db));
        var resultado = await handler.Handle(new EliminarTrabajadoresCommand([_ajenos.Trabajador.Id, _propios.Trabajador.Id]), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.IdsEliminados.Should().Equal(_propios.Trabajador.Id);
        resultado.Valor.Errores.Should().ContainSingle();
        (await ReleerAsync(_propios, d => d.Trabajador)).EstaEliminado.Should().BeTrue();
        (await ReleerAsync(_ajenos, d => d.Trabajador)).EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task El_alta_del_Vehiculo_exige_una_Empresa_del_Tenant_de_la_sesion()
    {
        const string matricula = "0156BCD";
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Empresa);
        var actual = new TenantActualAmbiental { TenantId = _propios.TenantId };
        var limite = new LimiteEmpresaPropia(s.Db, actual, new AlertaOperativaInerte(),
            new CandadoEmpresaPropia(s.Db, new TransaccionDeComando(s.Db), actual));
        var handler = new CrearVehiculoCommandHandler(new VehiculoRepository(s.Db), s.Db, s.Alcance, s.Db, limite, s.Alcance);
        var alta = new CrearVehiculoCommand(_ajenos.Empresa.Id, null, "Furgoneta", "Transit", matricula);

        var rechazo = await handler.Handle(alta, default);
        rechazo.Error.Codigo.Should().Be("Vehiculo.EmpresaNoEncontrada");
        var control = await handler.Handle(alta with { EmpresaId = _propios.Empresa.Id }, default);
        control.EsExitoso.Should().BeTrue();

        await using var lectura = Abrir(_propios);
        var creado = await lectura.Db.Vehiculos.SingleAsync(v => v.NumeroPlaca == matricula);
        creado.Id.Should().Be(control.Valor);
        creado.EmpresaId.Should().Be(_propios.Empresa.Id);
        await using var otra = Abrir(_ajenos);
        (await otra.Db.Vehiculos.IgnoreQueryFilters().AnyAsync(v => v.NumeroPlaca == matricula)).Should().BeFalse();
    }

    [Fact]
    public Task La_nota_del_Centro_solo_se_guarda_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Centro,
            (s, d) => new GuardarNotaInternaCentroCommandHandler(new CentroRepository(s.Db), s.Alcance, s.Db)
                .Handle(new GuardarNotaInternaCentroCommand(d.Centro.Id, "Turno de tarde", d.Centro.Version), default),
            "Centro.NoEncontrado", c => c.Notas.Should().Be("Turno de tarde"));

    [Fact]
    public Task La_nota_de_la_Empresa_subcontratada_solo_se_guarda_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.EmpresaSubcontratada,
            (s, d) => new GuardarNotaInternaSubcontrataCommandHandler(new EmpresaRepository(s.Db), s.Alcance, s.Db)
                .Handle(new GuardarNotaInternaSubcontrataCommand(
                    d.EmpresaSubcontratada.Id, "Equipo de montaje", d.EmpresaSubcontratada.Version), default),
            "Subcontrata.NoEncontrada", e => e.Notas.Should().Be("Equipo de montaje"));

    [Fact]
    public async Task La_ficha_de_la_Empresa_subcontratada_solo_se_lee_en_el_Tenant_propietario()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.EmpresaSubcontratada);
        var handler = new ObtenerSubcontrataPorIdQueryHandler(s.Db, s.Alcance, s.Notas);
        var propia = await handler.Handle(new ObtenerSubcontrataPorIdQuery(_propios.EmpresaSubcontratada.Id), default);
        propia!.Notas.Should().Be(_propios.EmpresaSubcontratada.Notas);
        (await handler.Handle(new ObtenerSubcontrataPorIdQuery(_ajenos.EmpresaSubcontratada.Id), default)).Should().BeNull();
    }
}
