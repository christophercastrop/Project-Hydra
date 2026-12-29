using CaeManager.Application.Empresas.Commands.EditarFichaEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarDelegacionEmpresaUOficio;
using CaeManager.Application.Empresas.Commands.GuardarDelegacionEmpresa;
using CaeManager.Application.Empresas.Commands.GuardarOficioEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerCatalogoTrabajadoresEmpresa;
using CaeManager.Application.Vehiculos.Commands.EditarVehiculo;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculo;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculos;
using CaeManager.Application.Vehiculos.Commands.GuardarNotaInternaVehiculo;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    [Fact]
    public Task El_firmante_de_documentos_solo_se_edita_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Empresa,
            (s, d) => new EditarFichaEmpresaCommandHandler(new EmpresaRepository(s.Db), s.Alcance, s.Db)
                .Handle(new EditarFichaEmpresaCommand(d.Empresa.Id, d.Empresa.Version,
                    CanalFirmaDocumentos: null, SelloCustodiadoPorOperadorCae: null, FirmanteDocumentos: "Ana Ruiz",
                    ModalidadOrganizacionPreventiva: null, OrganizacionSpa: null, ContactoSpaNombre: null,
                    ContactoSpaTelefono: null, ContactoSpaCorreo: null, Mutua: null, ContactoFormacionNombre: null,
                    ContactoFormacionTelefono: null, ContactoFormacionCorreo: null, TecnicoPrlNombre: null,
                    TecnicoPrlTelefono: null, TecnicoPrlCorreo: null), default),
            "Empresa.NoEncontrada", e => e.FirmanteDocumentos.Should().Be("Ana Ruiz"));

    [Fact]
    public Task El_contacto_de_reclamacion_solo_se_edita_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Delegacion,
            async (s, d) => await new GuardarDelegacionEmpresaCommandHandler(
                    new EmpresaRepository(s.Db), new CatalogoTrabajadoresEmpresaRepository(s.Db), s.Alcance)
                .Handle(new GuardarDelegacionEmpresaCommand(d.Empresa.Id, d.Delegacion.Id, "Oficina central",
                    "Ana Ruiz", "ana@ejemplo.test", null, d.Delegacion.Version), default),
            "Empresa.NoEncontrada", oficina => oficina.ContactoReclamacionCorreo.Should().Be("ana@ejemplo.test"));

    [Fact]
    public Task El_oficio_solo_se_renombra_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Oficio,
            async (s, d) => await new GuardarOficioEmpresaCommandHandler(
                    new EmpresaRepository(s.Db), new CatalogoTrabajadoresEmpresaRepository(s.Db), s.Alcance)
                .Handle(new GuardarOficioEmpresaCommand(d.Empresa.Id, d.Oficio.Id, "Soldadura", d.Oficio.Version), default),
            "Empresa.NoEncontrada", oficio => oficio.Nombre.Should().Be("Soldadura"));

    [Fact]
    public Task El_oficio_solo_se_elimina_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Oficio,
            (s, d) => new EliminarDelegacionEmpresaUOficioCommandHandler(
                    new EmpresaRepository(s.Db), new CatalogoTrabajadoresEmpresaRepository(s.Db), s.Alcance, s.Usuario, s.Db)
                .Handle(new EliminarDelegacionEmpresaUOficioCommand(d.Empresa.Id, CatalogoTrabajadoresEmpresa.OficioEmpresa,
                    d.Oficio.Id, d.Oficio.Version), default),
            "Empresa.NoEncontrada", oficio => oficio.EstaEliminado.Should().BeTrue());

    [Fact]
    public async Task El_catalogo_de_Trabajadores_solo_se_lee_en_el_Tenant_propietario()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Oficio);
        var handler = new ObtenerCatalogoTrabajadoresEmpresaQueryHandler(
            new CatalogoTrabajadoresEmpresaRepository(s.Db), s.Alcance, s.Notas);

        var propio = await handler.Handle(new ObtenerCatalogoTrabajadoresEmpresaQuery(_propios.Empresa.Id), default);
        propio.Oficios.Should().ContainSingle().Which.Id.Should().Be(_propios.Oficio.Id);
        propio.DelegacionesEmpresa.Should().ContainSingle().Which.Id.Should().Be(_propios.Delegacion.Id);
        var ajeno = await handler.Handle(new ObtenerCatalogoTrabajadoresEmpresaQuery(_ajenos.Empresa.Id), default);
        ajeno.Oficios.Should().BeEmpty();
        ajeno.DelegacionesEmpresa.Should().BeEmpty();
    }

    [Fact]
    public Task La_nota_del_Vehiculo_solo_se_guarda_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Vehiculo,
            (s, d) => new GuardarNotaInternaVehiculoCommandHandler(new VehiculoRepository(s.Db), s.Alcance, s.Db)
                .Handle(new GuardarNotaInternaVehiculoCommand(d.Vehiculo.Id, "Revisión", d.Vehiculo.Version), default),
            "Vehiculo.NoEncontrado", v => v.Notas.Should().Be("Revisión"));

    [Fact]
    public Task El_Vehiculo_solo_se_edita_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Vehiculo,
            (s, d) => new EditarVehiculoCommandHandler(new VehiculoRepository(s.Db), s.Alcance, s.Db)
                .Handle(new EditarVehiculoCommand(d.Vehiculo.Id, "Camión", "Modelo nuevo", "1234BCF", d.Vehiculo.Version), default),
            "Vehiculo.NoEncontrado", v => v.Modelo.Should().Be("Modelo nuevo"));

    [Fact]
    public Task El_Vehiculo_solo_se_elimina_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Vehiculo,
            (s, d) => new EliminarVehiculoCommandHandler(new VehiculoRepository(s.Db), s.Alcance, s.Db, s.Usuario)
                .Handle(new EliminarVehiculoCommand(d.Vehiculo.Id), default),
            "Vehiculo.NoEncontrado", v => v.EstaEliminado.Should().BeTrue());

    [Fact]
    public async Task La_baja_en_lote_solo_elimina_el_Vehiculo_propio()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Vehiculo);
        var handler = new EliminarVehiculosCommandHandler(new VehiculoRepository(s.Db), s.Alcance, s.Db, s.Usuario);
        var resultado = await handler.Handle(new EliminarVehiculosCommand([_ajenos.Vehiculo.Id, _propios.Vehiculo.Id]), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.IdsEliminados.Should().Equal(_propios.Vehiculo.Id);
        resultado.Valor.Errores.Should().ContainSingle();
        (await ReleerAsync(_propios, d => d.Vehiculo)).EstaEliminado.Should().BeTrue();
        (await ReleerAsync(_ajenos, d => d.Vehiculo)).EstaEliminado.Should().BeFalse();
    }
}
