using CaeManager.Application.Contactos.Commands.EliminarContactoAgenda;
using CaeManager.Application.Contactos.Commands.GuardarContactoAgenda;
using CaeManager.Application.Contactos.Queries.ObtenerAgendaContactos;
using CaeManager.Application.Trabajadores.Commands.AsignarAliasTrabajador;
using CaeManager.Application.Trabajadores.Commands.CorregirDocumentoIdentidadTrabajador;
using CaeManager.Application.Trabajadores.Commands.EditarFichaTrabajador;
using CaeManager.Application.Trabajadores.Commands.EditarTrabajador;
using CaeManager.Application.Trabajadores.Commands.FijarDelegacionEmpresaYOficioTrabajador;
using CaeManager.Application.Trabajadores.Commands.GuardarNotaInternaTrabajador;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionNuevo;
using CaeManager.Application.Trabajadores.Queries.ObtenerDeteccionesPendientes;
using CaeManager.Application.Trabajadores.Queries.ObtenerDeteccionesPorEmpresa;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadorPorId;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    [Fact]
    public async Task El_listado_de_personal_solo_muestra_las_detecciones_del_Tenant_de_la_sesion()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Deteccion);
        var pendientes = new ObtenerDeteccionesPendientesQueryHandler(s.Db, s.Db, s.Alcance);
        var porEmpresa = new ObtenerDeteccionesPorEmpresaQueryHandler(s.Db, s.Db, s.Alcance);

        var lista = await pendientes.Handle(new ObtenerDeteccionesPendientesQuery(), default);
        lista.Should().ContainSingle().Which.Id.Should().Be(_propios.Deteccion.Id);
        var propias = await porEmpresa.Handle(new ObtenerDeteccionesPorEmpresaQuery(_propios.Empresa.Id), default);
        propias.Valor.Should().ContainSingle().Which.Dni.Should().Be(_propios.Deteccion.Dni);
        var ajenas = await porEmpresa.Handle(new ObtenerDeteccionesPorEmpresaQuery(_ajenos.Empresa.Id), default);
        // Sin acotar la Empresa, un Administrador recibe una lista vacía: la detección ajena no aparece.
        ajenas.EsExitoso.Should().BeTrue();
        ajenas.Valor.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_el_Tenant_propietario_puede_dar_de_alta_a_la_persona_detectada()
    {
        await ComprobarEscrituraAsync(d => d.Deteccion,
            (s, d) => new ResolverDeteccionNuevoCommandHandler(new DeteccionTrabajadorRepository(s.Db),
                    new TrabajadorRepository(s.Db), s.Alcance, new TransaccionDeComando(s.Db), s.Db)
                .Handle(new ResolverDeteccionNuevoCommand(d.Deteccion.Id, true), default),
            "Deteccion.NoEncontrada", d => d.AccionTomada.Should().Be("Creado"));

        await using var propia = Abrir(_propios);
        await using var ajena = Abrir(_ajenos);
        (await propia.Db.Trabajadores.SingleAsync(t => t.Dni == _propios.Deteccion.Dni)).EmpresaId.Should().Be(_propios.Empresa.Id);
        (await ajena.Db.Trabajadores.AnyAsync(t => t.Dni == _ajenos.Deteccion.Dni)).Should().BeFalse();
    }

    [Fact]
    public async Task La_ficha_con_nota_interna_solo_se_lee_en_el_Tenant_propietario()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Trabajador);
        var handler = new ObtenerTrabajadorPorIdQueryHandler(s.Db, s.Db, s.Alcance, s.Notas);

        var propia = await handler.Handle(new ObtenerTrabajadorPorIdQuery(_propios.Trabajador.Id), default);
        propia!.Notas.Should().Be(_propios.Trabajador.Notas);
        (await handler.Handle(new ObtenerTrabajadorPorIdQuery(_ajenos.Trabajador.Id), default)).Should().BeNull();
    }

    [Fact]
    public Task La_nota_interna_solo_se_guarda_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new GuardarNotaInternaTrabajadorCommandHandler(new TrabajadorRepository(s.Db), s.Alcance, s.Db)
                .Handle(new GuardarNotaInternaTrabajadorCommand(d.Trabajador.Id, "Turno de mañana", d.Trabajador.Version), default),
            "Trabajador.NoEncontrado", t => t.Notas.Should().Be("Turno de mañana"));

    [Fact]
    public Task El_alias_solo_se_asigna_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new AsignarAliasTrabajadorCommandHandler(new TrabajadorRepository(s.Db), s.Alcance, s.Db)
                .Handle(new AsignarAliasTrabajadorCommand(d.Trabajador.Id, "Anita"), default),
            "Trabajador.NoEncontrado", t => t.Alias.Should().Be("Anita"));

    [Fact]
    public Task El_documento_de_identidad_solo_se_corrige_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new CorregirDocumentoIdentidadTrabajadorCommandHandler(new TrabajadorRepository(s.Db), s.Alcance, s.Db)
                .Handle(new CorregirDocumentoIdentidadTrabajadorCommand(d.Trabajador.Id, d.Trabajador.Version, "45678912S"), default),
            "Trabajador.NoEncontrado", t => t.Dni.Should().Be("45678912S"));

    [Fact]
    public Task El_correo_del_Trabajador_solo_se_edita_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new EditarTrabajadorCommandHandler(new TrabajadorRepository(s.Db), s.Alcance, s.Db)
                .Handle(new EditarTrabajadorCommand(d.Trabajador.Id, "Ana", "Martín", null,
                    "ana@ejemplo.test", null, Version: d.Trabajador.Version), default),
            "Trabajador.NoEncontrado", t => t.Email.Should().Be("ana@ejemplo.test"));

    [Fact]
    public Task El_contacto_de_emergencia_solo_se_edita_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new EditarFichaTrabajadorCommandHandler(
                    new TrabajadorRepository(s.Db), new CatalogoTrabajadoresEmpresaRepository(s.Db),
                    s.Alcance, s.Notas, s.Db)
                .Handle(new EditarFichaTrabajadorCommand(d.Trabajador.Id, d.Trabajador.Version,
                    null, "Soldadura", null, null, null, null, null, null, null, null, null,
                    ContactoEmergencia: new ContactoEmergenciaTrabajador("Luis", "600123456")), default),
            "Trabajador.NoEncontrado", t => t.ContactoEmergenciaTelefono.Should().Be("600123456"));

    [Fact]
    public Task El_oficio_del_Trabajador_solo_se_asigna_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Trabajador,
            (s, d) => new FijarDelegacionEmpresaYOficioTrabajadorCommandHandler(
                    new TrabajadorRepository(s.Db), new CatalogoTrabajadoresEmpresaRepository(s.Db), s.Alcance, s.Db)
                .Handle(new FijarDelegacionEmpresaYOficioTrabajadorCommand(
                    d.Trabajador.Id, d.Delegacion.Id, d.Oficio.Id, d.Trabajador.Version), default),
            "Trabajador.NoEncontrado", t =>
            {
                t.OficioEmpresaId.Should().Be(_propios.Oficio.Id);
                t.DelegacionEmpresaId.Should().Be(_propios.Delegacion.Id);
            });

    [Fact]
    public Task El_contacto_de_empresa_solo_se_edita_en_el_Tenant_propietario() =>
        ComprobarEscrituraAsync(d => d.Contacto,
            async (s, d) => await new GuardarContactoAgendaCommandHandler(
                    new ContactoAgendaRepository(s.Db), s.Db, s.Alcance,
                    s.Notas, s.Usuario, s.Db)
                .Handle(new GuardarContactoAgendaCommand(TipoPropietarioAgenda.Empresa, d.Empresa.Id,
                    d.Contacto.Id, "Ana Ruiz", d.Contacto.Email, null, null, null, false, false, false, [], []), default),
            "ContactoAgenda.NoEncontrado", c => c.Nombre.Should().Be("Ana Ruiz"));

    [Fact]
    public async Task La_agenda_solo_muestra_contactos_del_Tenant_propietario()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Contacto);
        var handler = new ObtenerAgendaContactosQueryHandler(s.Db, s.Db, s.Alcance, s.Notas);
        var propia = await handler.Handle(new ObtenerAgendaContactosQuery(TipoPropietarioAgenda.Empresa, _propios.Empresa.Id), default);
        propia.Should().ContainSingle().Which.Id.Should().Be(_propios.Contacto.Id);
        (await handler.Handle(new ObtenerAgendaContactosQuery(TipoPropietarioAgenda.Empresa, _ajenos.Empresa.Id), default))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task El_contacto_de_empresa_solo_se_elimina_en_el_Tenant_propietario()
    {
        await using (var s = Abrir(_propios))
        {
            await ComprobarRlsAsync(s, d => d.Contacto);
            var handler = new EliminarContactoAgendaCommandHandler(new ContactoAgendaRepository(s.Db), s.Alcance, s.Db);
            var rechazo = await handler.Handle(new EliminarContactoAgendaCommand(
                TipoPropietarioAgenda.Empresa, _ajenos.Empresa.Id, _ajenos.Contacto.Id), default);
            rechazo.Error.Codigo.Should().Be("ContactoAgenda.NoEncontrado");
            var control = await handler.Handle(new EliminarContactoAgendaCommand(
                TipoPropietarioAgenda.Empresa, _propios.Empresa.Id, _propios.Contacto.Id), default);
            control.EsExitoso.Should().BeTrue();
        }
        await using var lectura = Abrir(_propios);
        (await lectura.Db.ContactosAgenda.AnyAsync(c => c.Id == _propios.Contacto.Id)).Should().BeFalse();
        await using var otra = Abrir(_ajenos);
        (await otra.Db.ContactosAgenda.SingleAsync(c => c.Id == _ajenos.Contacto.Id)).Email.Should().Be(_ajenos.Contacto.Email);
    }
}
