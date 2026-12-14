using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task La_Gestora_CAE_interna_solo_ve_el_contrato_y_la_cola_con_cartera_en_la_raiz()
    {
        var administrador = Guid.NewGuid();
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        var actor = new CurrentUserServiceFalso(administrador, Roles.Administrador, _lector.Id, papel: PapelActivo.TenantDeOrigen);
        var gestora = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, _lector.Id, papel: PapelActivo.TenantDeOrigen);
        await using (var datos = Contexto(_lector.Id))
        {
            var rol = await datos.Roles.SingleAsync(r => r.Name == Roles.Administrador);
            Cuenta(datos, administrador, _lector.Id, rol.Id);
            var escritor = new AsignacionesOperativasWriter(datos, tenant, actor);
            await escritor.AsegurarOperacionRaizAsync(_lector.Id, DateTime.UtcNow.AddDays(-1));
            await datos.SaveChangesAsync();
        }

        await using var aplicacion = AplicacionLecturasInbound.Crear(_cadena, _lector.Id, _usuarioLector, gestora);
        await using (var peticion = aplicacion.CreateAsyncScope())
        {
            await AplicacionLecturasInbound.ComprobarContextoAsync(peticion.ServiceProvider, _lector.Id, _lector.Id, _usuarioLector);
            var consultas = peticion.ServiceProvider.GetRequiredService<ISender>();
            (await consultas.Send(new ObtenerContratosAccesoQuery())).Should().BeEmpty();
            (await consultas.Send(new ObtenerColaValidacionInboundQuery())).Should().BeEmpty();
        }

        await using (var administracion = AplicacionLecturasInbound.Crear(_cadena, _lector.Id, administrador, actor))
        await using (var peticion = administracion.CreateAsyncScope())
        {
            var servicios = peticion.ServiceProvider;
            var db = await AplicacionLecturasInbound.ComprobarContextoAsync(servicios, _lector.Id, _lector.Id, administrador);
            await ComprobarLecturaAsync(servicios.GetRequiredService<ISender>());
            var asignar = servicios.GetRequiredService<IRequestHandler<AsignarCarteraGestorCaeCommand, Result>>();
            var rechazo = await asignar.Handle(new AsignarCarteraGestorCaeCommand(_usuarioLector, [_lector.Id], null), CancellationToken.None);
            rechazo.Error.Should().Be(AsignarCarteraGestorCaeCommandHandler.EmpresaNoAsignable);
            (await db.AsignacionesCartera.AnyAsync(c => c.UsuarioId == _usuarioLector)).Should().BeFalse();
        }

        // El comando de «Asignar empresas» solo admite operaciones externas. Reproducimos aquí el acto de la siembra.
        await using (var datos = Contexto(_lector.Id))
        {
            var escritor = new AsignacionesOperativasWriter(datos, tenant, actor);
            await escritor.AsegurarCarteraTenantEnteroAsync(_lector.Id, _usuarioLector);
            await datos.SaveChangesAsync();
        }

        await using var nuevaPeticion = aplicacion.CreateAsyncScope();
        await AplicacionLecturasInbound.ComprobarContextoAsync(nuevaPeticion.ServiceProvider, _lector.Id, _lector.Id, _usuarioLector);
        await ComprobarLecturaAsync(nuevaPeticion.ServiceProvider.GetRequiredService<ISender>());

        async Task ComprobarLecturaAsync(ISender consultas)
        {
            (await consultas.Send(new ObtenerContratosAccesoQuery())).Should().Contain(c => c.Id == _vigente.Id);
            (await consultas.Send(new ObtenerColaValidacionInboundQuery())).Should()
                .Contain(d => d.ContratoAccesoId == _vigente.Id && d.DocumentoOrigenId == _deEmpresa);
        }
    }

    // A06a. Caracterización, no política: repetir en SQL la autoridad de Application cambiaría las dos primeras filas.
    [Fact]
    public async Task El_mismo_contrato_por_MediatR_y_por_las_funciones_SQL_segun_rol_y_Cliente_empresarial_visible()
    {
        var consulta = Guid.NewGuid();
        var fuera = Guid.NewGuid();
        await using (var tce = Contexto(_lector.Id))
        {
            var roles = await tce.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(tce, consulta, _lector.Id, roles[Roles.Consulta]);
            Cuenta(tce, fuera, _lector.Id, roles[Roles.GestorCae]);
            await tce.SaveChangesAsync();
        }

        // La apertura comprueba que la ruta pertenece al Tenant propietario.
        var ruta = $"{_contratista.Id:N}/empresa.pdf";
        var documento = Documento.DeEmpresa(_empresaPropia, _tipoDeEmpresa, _hoy, VigenciaDocumento.NoCaduca, ruta);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            tec.Documentos.Add(documento);
            await tec.SaveChangesAsync();
        }

        foreach (var (id, rol, visible, autorizado) in new[]
                 {
                     (consulta, Roles.Consulta, true, false),
                     (fuera, Roles.GestorCae, false, false),
                     (_usuarioLector, Roles.GestorCae, true, true)
                 })
        {
            var sesion = new CurrentUserServiceFalso(id, rol, _lector.Id, papel: PapelActivo.TenantDeOrigen);
            var ambito = new AlcanceDatosServiceFalso(clienteIds: visible ? [_vigente.ClienteEmpresarialId] : []);
            var originales = new OriginalesDePrueba();
            await using var proveedor = AplicacionLecturasInbound.Crear(_cadena, _lector.Id, id, sesion, ambito,
                servicios => servicios.AddSingleton<IAlmacenOriginalesInbound>(originales));
            await using var peticion = proveedor.CreateAsyncScope();
            var db = await AplicacionLecturasInbound.ComprobarContextoAsync(peticion.ServiceProvider, _lector.Id, _lector.Id, id);
            var mediador = peticion.ServiceProvider.GetRequiredService<ISender>();
            var contrato = _vigente.Id;
            var permiso = await mediador.Send(new ObtenerAutorizacionInboundQuery(contrato));
            var listado = await mediador.Send(new ObtenerDocumentosInboundQuery(contrato));
            var archivo = await mediador.Send(new ObtenerArchivoInboundQuery(contrato, documento.Id));
            var asignaciones = await mediador.Send(new ObtenerAsignacionesContratoAccesoQuery(contrato));
            if (autorizado)
            {
                permiso!.VigenteHoy.Should().BeTrue();
                listado!.Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, _deTrabajador, documento.Id]);
                archivo!.Contenido.Should().Equal(1, 2, 3);
                originales.Aperturas.Should().Equal(ruta);
                var ana = asignaciones!.Should().ContainSingle().Which;
                (ana.TrabajadorId, ana.Dni).Should().Be((_ana, "12345678Z"));
            }
            else
            {
                permiso.Should().BeNull();
                listado.Should().BeNull();
                archivo.Should().BeNull();
                asignaciones.Should().BeNull();
                originales.Aperturas.Should().BeEmpty();
            }
            await ComprobarTrazasAsync(id, documento.Id, autorizado ? 1 : 0);

            // Los adaptadores llaman a las funciones sin pasar por MediatR, incluida la reserva de las asignaciones.
            var lector = new LectorDocumentosInboundEnBase(db);
            (await lector.AutorizacionDelContratoAsync(contrato))!.VigenteHoy.Should().BeTrue();
            var filas = await lector.DocumentosAutorizadosAsync(contrato);
            filas.Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, _deTrabajador, documento.Id]);
            filas.Single(d => d.DocumentoId == _deTrabajador).TrabajadorDni.Should().Be("12345678Z");
            (await lector.ArchivoAutorizadoAsync(contrato, documento.Id))
                .Should().Be(new ArchivoInboundDto(documento.Id, _contratista.Id, ruta, false));
            var fila = (await new LectorAsignacionesContratoTceEnBase(db).AsignacionesDelContratoAsync(contrato))
                .Should().ContainSingle().Which;
            (fila.TrabajadorId, fila.Dni).Should().Be((_ana, "12345678Z"));
            await ComprobarTrazasAsync(id, documento.Id, autorizado ? 2 : 1);
        }
    }

    private async Task ComprobarTrazasAsync(Guid usuario, Guid documento, int lecturas)
    {
        var trazas = (await AccesosEnElTenantPropietarioAsync()).Where(a => a.UsuarioId == usuario).ToList();
        trazas.Should().HaveCount(3 * lecturas);
        if (lecturas == 0)
            return;

        trazas.Should().AllSatisfy(a =>
        {
            a.TenantId.Should().Be(_contratista.Id);
            a.TenantLectorId.Should().Be(_lector.Id);
            a.ContratoAccesoId.Should().Be(_vigente.Id);
            a.ConsentimientoId.Should().Be(_consentimiento);
            a.DocumentoId.Should().Be(a.Tipo == TipoAccesoLecturaInbound.Apertura ? documento : null);
        });
        foreach (var tipo in new[] { TipoAccesoLecturaInbound.Listado, TipoAccesoLecturaInbound.Apertura, TipoAccesoLecturaInbound.Asignaciones })
            trazas.Count(a => a.Tipo == tipo).Should().Be(lecturas);
    }
}
