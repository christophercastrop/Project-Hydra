using CaeManager.Application.Centros;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Visitas;
using MediatR;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using CaeManager.Application.Proyectos;
using CaeManager.Domain.Auditoria;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Clientes.Commands.RestaurarCliente;
using CaeManager.Application.Documentos.Commands.RestaurarDocumento;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Commands.RestaurarEmpresa;
using CaeManager.Application.Gestiones.Commands.RestaurarGestion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Proyectos.Commands.RestaurarProyecto;
using CaeManager.Application.Subcontratas.Commands.RestaurarSubcontrata;
using CaeManager.Application.Subcontratas.Commands.RestaurarVerificacionExterna;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;
using CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculo;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Centro = CaeManager.Domain.Centros.Centro;

namespace CaeManager.IntegrationTests.Auditoria;

/// <summary>
/// Fase D ("Deshacer al eliminar"): <c>EntidadBase.Restaurar()</c> vivía sin
/// usar en el dominio — estos son los primeros tests que ejercitan el
/// camino completo Command → IgnoreQueryFilters() → Restaurar() →
/// SaveChanges, contra PostgreSQL real. Cada entidad lleva dos casos: se
/// restaura de verdad, y un Id de otro tenant nunca se restaura — la
/// frontera de seguridad que <c>IgnoreQueryFilters()</c> podría romper si
/// no se acotara el TenantId a mano (ver el comentario de
/// RestaurarClienteCommand).
/// </summary>
public class RestaurarEntidadesTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otroTenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Restaura_un_cliente_eliminado()
    {
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Restaurar S.L.", "B12345674", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();
            cliente.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarClienteCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarClienteCommand(clienteId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Empresas.SingleAsync(c => c.Id == clienteId)).EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task Un_cliente_eliminado_fuera_de_la_cartera_no_se_restaura()
    {
        // Auditoría Módulo 5, hallazgo crítico 8/9: mismo tenant, pero sin
        // autoridad de cartera sobre el cliente.
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente Fuera De Cartera S.L.", "B12345674", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();
            cliente.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]);
        var handler = new RestaurarClienteCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, alcance, contextoRestaurar, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarClienteCommand(clienteId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        (await contextoRestaurar.Empresas.IgnoreQueryFilters().SingleAsync(c => c.Id == clienteId))
            .EstaEliminado.Should().BeTrue("sin autoridad sobre el cliente, la restauración no debe ejecutarse");
    }

    [Fact]
    public async Task Un_cliente_eliminado_de_otro_tenant_no_se_restaura()
    {
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente Ajeno S.L.", "B12345674", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();
            cliente.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        await using var contextoAtacante = CrearContexto(_otroTenant);
        var handler = new RestaurarClienteCommandHandler(
            contextoAtacante, new TenantActualAmbiental { TenantId = _otroTenant }, new AlcanceDatosServiceFalso(), contextoAtacante, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarClienteCommand(clienteId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
    }

    [Fact]
    public async Task Restaura_una_empresa_eliminada()
    {
        Guid empresaId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Restaurar Empresa S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            empresa.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            empresaId = empresa.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarEmpresaCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar(), new CaeManager.Infrastructure.Persistence.Repositories.RelacionEmpresarialRepository(contextoRestaurar), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);

        var resultado = await handler.Handle(new RestaurarEmpresaCommand(empresaId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Empresas.SingleAsync(e => e.Id == empresaId)).EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task Una_empresa_eliminada_fuera_de_la_cartera_no_se_restaura()
    {
        Guid empresaId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa Fuera De Cartera S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            empresa.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            empresaId = empresa.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var alcance = new AlcanceDatosServiceFalso(empresaIds: [Guid.NewGuid()]);
        var handler = new RestaurarEmpresaCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, alcance, contextoRestaurar, new LimiteEmpresaPropiaSinAplicar(), new CaeManager.Infrastructure.Persistence.Repositories.RelacionEmpresarialRepository(contextoRestaurar), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);

        var resultado = await handler.Handle(new RestaurarEmpresaCommand(empresaId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        (await contextoRestaurar.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == empresaId))
            .EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Una_empresa_eliminada_de_otro_tenant_no_se_restaura()
    {
        Guid empresaId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa Ajena S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            empresa.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            empresaId = empresa.Id;
        }

        await using var contextoAtacante = CrearContexto(_otroTenant);
        var handler = new RestaurarEmpresaCommandHandler(
            contextoAtacante, new TenantActualAmbiental { TenantId = _otroTenant }, new AlcanceDatosServiceFalso(), contextoAtacante, new LimiteEmpresaPropiaSinAplicar(), new CaeManager.Infrastructure.Persistence.Repositories.RelacionEmpresarialRepository(contextoAtacante), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);

        var resultado = await handler.Handle(new RestaurarEmpresaCommand(empresaId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
    }

    [Fact]
    public async Task Restaura_un_centro_eliminado()
    {
        Guid centroId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente del Centro S.L.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa del Centro S.L.", "B87654323");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro a restaurar");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            centro.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            centroId = centro.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarCentroCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar, AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new CentroRepository(contextoRestaurar), new InvalidadorAlcanceInerte(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarCentroCommand(centroId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Centros.SingleAsync(c => c.Id == centroId)).EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [InlineData("Empresa")]
    [InlineData("Cliente")]
    [InlineData("Subcontrata")]
    public async Task Restaurar_una_empresa_no_se_repite_sobre_una_baja_posterior(string via)
    {
        Guid id;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = via switch
            {
                "Cliente" => Empresa.CrearComoCliente("Cliente empresarial", "B12345674", false, null, null),
                "Subcontrata" => Empresa.CrearComoSubcontrata("Empresa subcontratada", "B10380210", "Gestionada"),
                _ => new Empresa("Empresa a restaurar", "B87654323"),
            };
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            empresa.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            id = empresa.Id;
        }

        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var otra = CrearContexto(_tenant);
            (await otra.Empresas.SingleAsync(e => e.Id == id)).MarcarComoEliminado(Guid.NewGuid());
            await otra.SaveChangesAsync();
        });
        await using (var contexto = CrearContexto(_tenant, perdida))
        {
            var tenant = new TenantActualAmbiental { TenantId = _tenant };
            var limite = new LimiteEmpresaPropia(contexto, tenant, new AlertaOperativaInerte(),
                new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), tenant));
            var alcance = new AlcanceDatosServiceFalso();
            var relaciones = new RelacionEmpresarialRepository(contexto);
            var resultado = via switch
            {
                "Cliente" => await new RestaurarClienteCommandHandler(contexto, tenant, alcance, contexto, limite)
                    .Handle(new RestaurarClienteCommand(id), default),
                "Subcontrata" => await new RestaurarSubcontrataCommandHandler(
                        contexto, tenant, alcance, contexto, limite, relaciones, OutboundTenantTecAbierto.Instancia)
                    .Handle(new RestaurarSubcontrataCommand(id), default),
                _ => await new RestaurarEmpresaCommandHandler(
                        contexto, tenant, alcance, contexto, limite, relaciones, OutboundTenantTecAbierto.Instancia)
                    .Handle(new RestaurarEmpresaCommand(id), default),
            };
            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        }

        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == id)).EstaEliminado.Should().BeTrue();
    }

    /// <summary>
    /// Alguien elimina otra vez justo después de confirmarse la restauración, y quien restauraba no recibe la respuesta: el
    /// reintento reconoce la suya y no deshace la segunda eliminación.
    /// </summary>
    [Fact]
    public async Task Restaurar_un_centro_no_se_repite_sobre_una_eliminacion_posterior()
    {
        Guid centroId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente del Centro S.L.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa del Centro S.L.", "B87654323");
            contexto.Empresas.AddRange(cliente, empresa);
            await contexto.SaveChangesAsync();
            var centro = new Centro(cliente.Id, empresa.Id, "Centro a restaurar");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            centro.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            centroId = centro.Id;
        }

        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var otra = CrearContexto(_tenant);
            (await otra.Centros.SingleAsync(c => c.Id == centroId)).MarcarComoEliminado(Guid.NewGuid());
            await otra.SaveChangesAsync();
        });
        await using (var contexto = CrearContexto(_tenant, perdida))
        {
            var tenant = new TenantActualAmbiental { TenantId = _tenant };
            var resultado = await new RestaurarCentroCommandHandler(
                contexto, tenant, new AlcanceDatosServiceFalso(), contexto, AltaAcreditacionesDePrueba.Con(contexto),
                new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), tenant),
                new CentroRepository(contexto), new InvalidadorAlcanceInerte(), contexto, new LimiteEmpresaPropiaSinAplicar())
                .Handle(new RestaurarCentroCommand(centroId), default);

            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        }

        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Centros.AnyAsync(c => c.Id == centroId)).Should().BeFalse("la eliminación posterior se conserva");
    }

    [Theory]
    [InlineData("nombre", "Centro.NombreDuplicado")]
    [InlineData("titular", "Centro.EmpresaDadaDeBaja")]
    [InlineData("empresa", "Centro.EmpresaDadaDeBaja")]
    public async Task Restaurar_un_centro_requiere_nombre_disponible_y_ambas_empresas_activas(string cambio, string codigo)
    {
        await using var contexto = CrearContexto(_tenant);
        var titular = Empresa.CrearComoCliente("Empresa titular de prueba", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa de prueba", "B87654323");
        contexto.Empresas.AddRange(titular, empresa);
        await contexto.SaveChangesAsync();
        var centro = new Centro(titular.Id, empresa.Id, "Planta norte");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        centro.MarcarComoEliminado(Guid.NewGuid());
        await contexto.SaveChangesAsync();

        await using (var otraEdicion = CrearContexto(_tenant))
        {
            if (cambio == "nombre")
                otraEdicion.Centros.Add(new Centro(titular.Id, empresa.Id, "PLANTA NORTE"));
            else
            {
                var id = cambio == "titular" ? titular.Id : empresa.Id;
                (await otraEdicion.Empresas.SingleAsync(e => e.Id == id)).MarcarComoEliminado(Guid.NewGuid());
            }
            await otraEdicion.SaveChangesAsync();
        }

        var handler = new RestaurarCentroCommandHandler(
            contexto, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contexto,
            AltaAcreditacionesDePrueba.Con(contexto), new SerializacionAltasSinBloqueo(), new CentroRepository(contexto),
            new InvalidadorAlcanceInerte(), contexto, new LimiteEmpresaPropiaSinAplicar());
        var resultado = await handler.Handle(new RestaurarCentroCommand(centro.Id), default);

        resultado.Error.Codigo.Should().Be(codigo);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Centros.AnyAsync(c => c.Id == centro.Id)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_gestor_cae_restaura_un_centro_con_la_misma_cartera_que_permite_su_baja(bool tenantEntero)
    {
        var gestorAutorizado = Guid.NewGuid();
        var gestorDeOtraOperacion = Guid.NewGuid();
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        Guid centroId;

        await using (var contexto = CrearContexto(_tenant))
        {
            var titular = tenantEntero
                ? Empresa.CrearComoContraparte("Empresa titular", "B12345674")
                : Empresa.CrearComoCliente("Empresa titular", "B12345674", false, null, null);
            var otroClienteEmpresarial = Empresa.CrearComoCliente("Otro Cliente empresarial", "B87654323", false, null, null);
            var empresaPropia = new Empresa("Empresa propia");
            contexto.Empresas.AddRange(titular, otroClienteEmpresarial, empresaPropia);
            await contexto.SaveChangesAsync();

            var centro = new Centro(titular.Id, empresaPropia.Id, "Centro de Trabajo a restaurar");
            contexto.Centros.Add(centro);
            AsignarCartera(contexto, gestorAutorizado, tenantEntero ? null : titular.Id);
            AsignarCartera(contexto, gestorDeOtraOperacion, otroClienteEmpresarial.Id);
            await contexto.SaveChangesAsync();
            centroId = centro.Id;
        }

        await using (var contexto = CrearContexto(_tenant))
        {
            var usuario = UsuarioGestor(gestorAutorizado);
            var alcance = AlcanceDelGestor(contexto, usuario, tenant);
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().Be(tenantEntero);

            var eliminar = new EliminarCentroCommandHandler(new CentroRepository(contexto), new AsignacionRepository(contexto),
                alcance, contexto, usuario, new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte());
            (await eliminar.Handle(new EliminarCentroCommand(centroId), default)).EsExitoso.Should().BeTrue();
        }

        await using (var contexto = CrearContexto(_tenant))
        {
            var restaurar = CrearRestaurador(contexto, gestorDeOtraOperacion);
            var ajeno = await restaurar.Handle(new RestaurarCentroCommand(centroId), default);
            var inexistente = await restaurar.Handle(new RestaurarCentroCommand(Guid.NewGuid()), default);

            ajeno.EsFallido.Should().BeTrue();
            inexistente.Error.Codigo.Should().Be("Centro.NoEncontrado");
            ajeno.Error.Codigo.Should().Be(inexistente.Error.Codigo);
            ajeno.Error.Mensaje.Should().Be(inexistente.Error.Mensaje);
            (await contexto.Centros.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == centroId))
                .EstaEliminado.Should().BeTrue();
        }

        await using var contextoAutorizado = CrearContexto(_tenant);
        (await CrearRestaurador(contextoAutorizado, gestorAutorizado).Handle(new RestaurarCentroCommand(centroId), default))
            .EsExitoso.Should().BeTrue();
        (await contextoAutorizado.Centros.AnyAsync(c => c.Id == centroId)).Should().BeTrue();

        RestaurarCentroCommandHandler CrearRestaurador(CaeManagerDbContext contexto, Guid gestor)
        {
            var alcance = AlcanceDelGestor(contexto, UsuarioGestor(gestor), tenant);
            return new RestaurarCentroCommandHandler(contexto, tenant, alcance, contexto,
                AltaAcreditacionesDePrueba.Con(contexto), new SerializacionAltasSinBloqueo(), new CentroRepository(contexto), alcance, contexto, new LimiteEmpresaPropiaSinAplicar());
        }
    }

    [Fact]
    public async Task Restaurar_un_centro_acredita_ante_su_acceso_de_plataforma_el_documento_de_empresa_creado_mientras_estaba_eliminado()
    {
        // Regla A-1 bajo RLS: el Documento de Empresa nace mientras el Centro está eliminado, así que su alta no lo ve.
        // Al restaurarlo, el acceso de plataforma del Centro recibe el Documento; el acceso por correo, no.
        Guid centroId, documentoId, accesoPlataformaId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente del Centro S.L.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa del Centro S.L.", "B87654323");
            var tipo = new TipoDocumento("Seguro de responsabilidad civil", 12, aplicaVencimientoAutomatico: true, orden: 1,
                AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro a restaurar");
            // El acceso de plataforma apunta a un Proveedor que tiene que existir (FK de CanalesGestionDocumental).
            var proveedor = new CaeManager.Domain.Integraciones.ProveedorPlataformaCae(
                $"prueba-{Guid.NewGuid():N}", "Portal de prueba");
            contexto.Centros.Add(centro);
            contexto.ProveedoresPlataformaCae.Add(proveedor);
            await contexto.SaveChangesAsync();
            var accesoPlataforma = CaeManager.Domain.Centros.CanalGestionDocumental.DePlataforma(
                centro.Id, "Plataforma", proveedor.Id, null, null, null);
            contexto.CanalesGestionDocumental.Add(accesoPlataforma);
            contexto.CanalesGestionDocumental.Add(CaeManager.Domain.Centros.CanalGestionDocumental.PorEmail(
                centro.Id, "Correo CAE", "cae@ejemplo.invalid", null));
            centro.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();

            var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, new DateOnly(2026, 1, 15),
                VigenciaDocumento.VenceEl(new DateOnly(2031, 1, 15)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            (centroId, documentoId, accesoPlataformaId) = (centro.Id, documento.Id, accesoPlataforma.Id);
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        (await contextoRestaurar.AcreditacionesDocumentoPlataforma.CountAsync(a => a.DocumentoId == documentoId))
            .Should().Be(0, "mientras el Centro está eliminado, la regla A-1 no lo ve");
        var handler = new RestaurarCentroCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar,
            AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new CentroRepository(contextoRestaurar), new InvalidadorAlcanceInerte(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarCentroCommand(centroId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        await using var contextoComprobar = CrearContexto(_tenant);
        (await contextoComprobar.AcreditacionesDocumentoPlataforma
                .Where(a => a.DocumentoId == documentoId)
                .Select(a => a.CanalGestionDocumentalId)
                .ToListAsync())
            .Should().BeEquivalentTo([accesoPlataformaId]);
    }

    [Fact]
    public async Task Un_centro_eliminado_fuera_de_la_cartera_no_se_restaura()
    {
        // El filtro de soft delete excluiría al propio centro de
        // ObtenerCentroIdsVisiblesAsync — la autoridad se comprueba por el
        // ClienteId persistido, no por CentroVisibleAsync.
        Guid centroId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente Centro Fuera De Cartera S.L.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa Centro Fuera De Cartera S.L.", "B87654323");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro fuera de cartera");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            centro.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            centroId = centro.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]);
        var handler = new RestaurarCentroCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, alcance, contextoRestaurar, AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new CentroRepository(contextoRestaurar), new InvalidadorAlcanceInerte(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarCentroCommand(centroId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        (await contextoRestaurar.Centros.IgnoreQueryFilters().SingleAsync(c => c.Id == centroId))
            .EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Un_centro_eliminado_de_otro_tenant_no_se_restaura()
    {
        Guid centroId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente del Centro Ajeno S.L.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa del Centro Ajeno S.L.", "B87654323");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro ajeno");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            centro.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            centroId = centro.Id;
        }

        await using var contextoAtacante = CrearContexto(_otroTenant);
        var handler = new RestaurarCentroCommandHandler(
            contextoAtacante, new TenantActualAmbiental { TenantId = _otroTenant }, new AlcanceDatosServiceFalso(), contextoAtacante, AltaAcreditacionesDePrueba.Con(contextoAtacante), new SerializacionAltasSinBloqueo(), new CentroRepository(contextoAtacante), new InvalidadorAlcanceInerte(), contextoAtacante, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarCentroCommand(centroId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
    }

    [Fact]
    public async Task Restaura_un_trabajador_eliminado()
    {
        Guid trabajadorId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa del Trabajador S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Restaurar", "Trabajador", "77189989B");
            contexto.Trabajadores.Add(trabajador);
            await contexto.SaveChangesAsync();
            trabajador.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            trabajadorId = trabajador.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarTrabajadorCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), new CaeManager.Infrastructure.Persistence.Repositories.CatalogoTrabajadoresEmpresaRepository(contextoRestaurar), contextoRestaurar,
            new TransaccionDeComando(contextoRestaurar), []);

        var resultado = await handler.Handle(new RestaurarTrabajadorCommand(trabajadorId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Trabajadores.SingleAsync(t => t.Id == trabajadorId)).EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task Un_gestor_cae_con_cartera_universal_elimina_y_restaura_un_trabajador_con_la_empresa_empleadora_eliminada()
    {
        var gestorCaeId = Guid.NewGuid();
        var usuario = new CurrentUserServiceFalso(gestorCaeId, Roles.GestorCae, tenantOrigenId: _tenant);
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        Guid empresaEmpleadoraId;
        Guid trabajadorId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresaEmpleadora = new Empresa("Empresa empleadora S.L.", "B87654323");
            var trabajador = Trabajador.DeEmpresa(empresaEmpleadora.Id, "Restaurar", "Trabajador", "77189989B");
            var ahora = DateTime.UtcNow;
            var operacion = AsignacionOperacion.Raiz(_tenant, ServicioCae.Outbound, ahora, ahora);
            contexto.Empresas.Add(empresaEmpleadora);
            contexto.Trabajadores.Add(trabajador);
            contexto.AsignacionesOperacion.Add(operacion);
            contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
                operacion, gestorCaeId, AmbitoAsignacion.Universal, ahora, null, ahora));
            await contexto.SaveChangesAsync();

            empresaEmpleadora.MarcarComoEliminado(gestorCaeId);
            await contexto.SaveChangesAsync();
            empresaEmpleadoraId = empresaEmpleadora.Id;
            trabajadorId = trabajador.Id;
        }

        await using (var contexto = CrearContexto(_tenant))
        {
            var alcance = new AlcanceDatosService(contexto, usuario, tenantActual, new SesionPrivilegiadaAusente());
            var idsTrabajadoresDelTenant = await contexto.Trabajadores.Select(t => t.Id).ToListAsync();
            var idsTrabajadoresVisibles = await alcance.ObtenerTrabajadorIdsVisiblesAsync();
            var alcanzaElTenantEntero = await alcance.AlcanzaElTenantEnteroAsync();
            alcanzaElTenantEntero.Should().BeTrue();
            (idsTrabajadoresVisibles is null || idsTrabajadoresDelTenant.All(idsTrabajadoresVisibles.Contains))
                .Should().Be(alcanzaElTenantEntero);

            var eliminar = new EliminarTrabajadorCommandHandler(
                new TrabajadorRepository(contexto), new AsignacionRepository(contexto), new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(contexto)), alcance, contexto, usuario,
                new TransaccionDeComando(contexto), new CandadoTrabajador(contexto));
            var resultadoBorrado = await eliminar.Handle(new EliminarTrabajadorCommand(trabajadorId), CancellationToken.None);
            resultadoBorrado.EsExitoso.Should().BeTrue();
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var alcanceRestaurar = new AlcanceDatosService(contextoRestaurar, usuario, tenantActual, new SesionPrivilegiadaAusente());
        (await alcanceRestaurar.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcanceRestaurar.EmpresaParaGestionVisibleAsync(empresaEmpleadoraId)).Should().BeFalse();

        var restaurar = new RestaurarTrabajadorCommandHandler(
            contextoRestaurar, tenantActual, alcanceRestaurar,
            new CatalogoTrabajadoresEmpresaRepository(contextoRestaurar), contextoRestaurar,
            new TransaccionDeComando(contextoRestaurar), []);
        var resultado = await restaurar.Handle(new RestaurarTrabajadorCommand(trabajadorId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Trabajadores.AnyAsync(t => t.Id == trabajadorId)).Should().BeTrue();
    }

    [Fact]
    public async Task Un_trabajador_eliminado_fuera_de_la_cartera_no_se_restaura()
    {
        // La autoridad se comprueba por el empleador (EmpresaId) persistido,
        // no por TrabajadorVisibleAsync — mismo motivo que en Centro.
        var gestorCaeId = Guid.NewGuid();
        var usuario = new CurrentUserServiceFalso(gestorCaeId, Roles.GestorCae, tenantOrigenId: _tenant);
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        Guid trabajadorId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresaEmpleadora = Empresa.CrearComoContraparte("Empresa empleadora fuera de cartera S.L.", "B87654323");
            var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial de la operación S.L.", "B12345674", false, null, null);
            contexto.Empresas.AddRange(empresaEmpleadora, clienteEmpresarial);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresaEmpleadora.Id, "Fuera", "De Cartera", "77189989B");
            var ahora = DateTime.UtcNow;
            var operacion = AsignacionOperacion.Interna(_tenant, ServicioCae.Outbound,
                AmbitoAsignacion.DeRelacionCliente(clienteEmpresarial.Id), ahora, null, ahora);
            contexto.Trabajadores.Add(trabajador);
            contexto.AsignacionesOperacion.Add(operacion);
            contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
                operacion, gestorCaeId, AmbitoAsignacion.Universal, ahora, null, ahora));
            await contexto.SaveChangesAsync();

            var alcance = new AlcanceDatosService(contexto, usuario, tenantActual, new SesionPrivilegiadaAusente());
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().Equal(clienteEmpresarial.Id);
            var idsTrabajadoresDelTenant = await contexto.Trabajadores.Select(t => t.Id).ToListAsync();
            idsTrabajadoresDelTenant.Should().Contain(trabajador.Id);
            var idsTrabajadoresVisibles = await alcance.ObtenerTrabajadorIdsVisiblesAsync();
            var alcanzaElTenantEntero = await alcance.AlcanzaElTenantEnteroAsync();
            alcanzaElTenantEntero.Should().BeFalse();
            (idsTrabajadoresVisibles is null || idsTrabajadoresDelTenant.All(idsTrabajadoresVisibles.Contains))
                .Should().Be(alcanzaElTenantEntero);

            trabajador.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            trabajadorId = trabajador.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var alcanceRestaurar = new AlcanceDatosService(contextoRestaurar, usuario, tenantActual, new SesionPrivilegiadaAusente());
        var handler = new RestaurarTrabajadorCommandHandler(
            contextoRestaurar, tenantActual, alcanceRestaurar,
            new CatalogoTrabajadoresEmpresaRepository(contextoRestaurar), contextoRestaurar,
            new TransaccionDeComando(contextoRestaurar), []);

        var resultado = await handler.Handle(new RestaurarTrabajadorCommand(trabajadorId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        (await contextoRestaurar.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == trabajadorId))
            .EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Un_trabajador_eliminado_de_otro_tenant_no_se_restaura()
    {
        Guid trabajadorId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa del Trabajador Ajeno S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ajeno", "Trabajador", "12345678Z");
            contexto.Trabajadores.Add(trabajador);
            await contexto.SaveChangesAsync();
            trabajador.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            trabajadorId = trabajador.Id;
        }

        await using var contextoAtacante = CrearContexto(_otroTenant);
        var handler = new RestaurarTrabajadorCommandHandler(
            contextoAtacante, new TenantActualAmbiental { TenantId = _otroTenant }, new AlcanceDatosServiceFalso(), new CaeManager.Infrastructure.Persistence.Repositories.CatalogoTrabajadoresEmpresaRepository(contextoAtacante), contextoAtacante,
            new TransaccionDeComando(contextoAtacante), []);

        var resultado = await handler.Handle(new RestaurarTrabajadorCommand(trabajadorId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador, false, false, false)]
    [InlineData(AmbitoAplicacion.Trabajador, true, false, false)]
    [InlineData(AmbitoAplicacion.Trabajador, true, true, false)]
    [InlineData(AmbitoAplicacion.Empresa, false, false, false)]
    [InlineData(AmbitoAplicacion.Empresa, true, false, false)]
    [InlineData(AmbitoAplicacion.Empresa, true, true, false)]
    [InlineData(AmbitoAplicacion.Trabajador, false, false, true)]
    [InlineData(AmbitoAplicacion.Empresa, false, false, true)]
    public async Task Restaurar_el_ultimo_documento_sella_la_visita_una_vez_tras_confirmar(
        AmbitoAplicacion ambito, bool perderRespuesta, bool fallarAntesDelPrimerCommit, bool cancelarTrasConfirmar)
    {
        var hoy = DiaDeNegocio.Hoy();
        var clienteEmpresarial = Empresa.CrearComoCliente("Destino S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Montajes S.L.", "B87654323");
        var centro = new Centro(clienteEmpresarial.Id, empresa.Id, "Planta");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "77189989B");
        var tipo = new TipoDocumento("Certificado", null, false, 1, ambito, RequisitoDocumental.Si);
        var documento = ambito == AmbitoAplicacion.Empresa
            ? Documento.DeEmpresa(empresa.Id, tipo.Id, hoy, VigenciaDocumento.NoCaduca)
            : Documento.DeTrabajador(trabajador.Id, tipo.Id, hoy, VigenciaDocumento.NoCaduca);
        var visita = new Visita(centro.Id, hoy.AddDays(2), hoy.AddDays(3), null);
        visita.RegistrarOrigenSolicitud(Guid.NewGuid(), DateTime.UtcNow.AddHours(-1));
        await using (var siembra = CrearContexto(_tenant))
        {
            siembra.AddRange(new ParametroSistema(30, 15), clienteEmpresarial, empresa, centro, trabajador, tipo,
                new TipoDocumentoCentro(tipo.Id, centro.Id, incluido: true, bloqueaAcceso: true),
                documento, visita, new VisitaTrabajador(visita.Id, trabajador.Id));
            await siembra.SaveChangesAsync();
            documento.MarcarComoEliminado(Guid.NewGuid());
            await siembra.SaveChangesAsync();
        }

        var perdida = perderRespuesta ? new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: fallarAntesDelPrimerCommit) : null;
        using var peticion = new CancellationTokenSource();
        await using var contexto = CrearContexto(_tenant, perdida, cancelarTrasConfirmar ? new CancelacionTrasConfirmar(peticion) : null);
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        var alcance = new AlcanceDatosServiceFalso();
        var evaluador = new EvaluadorExpedienteVisitaService(contexto, contexto, contexto, contexto,
            new EvaluacionDeAccesoPorCentroService(contexto, contexto, contexto, contexto, contexto, alcance),
            contexto, new VisitaRepository(contexto), contexto, NullLogger<EvaluadorExpedienteVisitaService>.Instance);
        (await evaluador.EvaluarAsync(visita.Id)).Should().BeFalse("falta el único Documento bloqueante");

        await using var lectura = CrearContexto(_tenant);
        var publicaciones = new PublicacionesDeDocumento(contexto, lectura);
        using var servicios = new ServiceCollection()
            .AddSingleton<IDocumentoRepository>(new DocumentoRepository(contexto))
            .AddSingleton<ITenantActual>(tenant)
            .AddSingleton<IAlcanceDatosService>(alcance)
            .AddSingleton<IProyectosQueryContext>(contexto)
            .AddSingleton<IUnitOfWork>(contexto)
            .AddSingleton<IAltaAcreditacionesPlataformaService>(AltaAcreditacionesDePrueba.Con(contexto))
            .AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(contexto))
            .AddSingleton<ISerializacionAltasAcreditacionEmpresa>(
                new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), tenant))
            .AddSingleton<IInvalidadorAlcance>(new InvalidadorAlcanceInerte())
            .AddSingleton<IPublisher>(sp => new Mediator(sp))
            .AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(publicaciones)
            .AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(
                new EvaluarExpedienteAlCambiarDocumentacionHandler(evaluador, NullLogger<EvaluarExpedienteAlCambiarDocumentacionHandler>.Instance))
            .AddTransient<RestaurarDocumentoCommandHandler>()
            .BuildServiceProvider();
        var handler = servicios.GetRequiredService<RestaurarDocumentoCommandHandler>();
        var orden = new RestaurarDocumentoCommand(documento.Id);

        var resultado = await handler.Handle(orden, peticion.Token);

        peticion.IsCancellationRequested.Should().Be(cancelarTrasConfirmar);
        if (perdida is not null) perdida.Provocada.Should().BeTrue();
        (await lectura.Documentos.AnyAsync(d => d.Id == documento.Id)).Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        (await lectura.Visitas.SingleAsync(v => v.Id == visita.Id)).FechaHoraExpedienteCompletoUtc.Should().NotBeNull();
        publicaciones.Ids.Should().Equal(documento.Id);

        (await handler.Handle(orden, CancellationToken.None)).Error.Codigo.Should().Be("Documento.NoEncontrado");
        publicaciones.Ids.Should().Equal([documento.Id], "un rechazo no publica");
    }

    private sealed class CancelacionTrasConfirmar(CancellationTokenSource peticion) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            peticion.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class PublicacionesDeDocumento(CaeManagerDbContext escritura, CaeManagerDbContext lectura)
        : INotificationHandler<DocumentacionCambiadaEvent>
    {
        public List<Guid> Ids { get; } = [];

        public async Task Handle(DocumentacionCambiadaEvent notification, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            escritura.Database.CurrentTransaction.Should().BeNull("la publicación queda fuera del cuerpo reintentable");
            (await lectura.Documentos.AnyAsync(d => d.Id == notification.DocumentoId, cancellationToken))
                .Should().BeTrue("otra conexión ya debe ver el Documento restaurado");
            Ids.Add(notification.DocumentoId);
        }
    }

    [Fact]
    public async Task Restaura_un_documento_eliminado()
    {
        Guid documentoId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa del Documento S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Documento", "Trabajador", "77189989B");
            contexto.Trabajadores.Add(trabajador);

            var tipoDocumento = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();

            var documento = Documento.DeTrabajador(
                trabajador.Id, tipoDocumento.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            documento.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            documentoId = documento.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarDocumentoCommandHandler(
            new DocumentoRepository(contextoRestaurar), new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(),
            contextoRestaurar, contextoRestaurar, AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte(), new PublisherFalso(),
            new TransaccionDeComando(contextoRestaurar));

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documentoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Documentos.SingleAsync(d => d.Id == documentoId)).EstaEliminado.Should().BeFalse();
    }

    /// <summary>
    /// Un Documento de Empresa se restaura bajo el candado de la regla A-1 y se vuelve a cargar dentro: la segunda carga
    /// relee (ReloadAsync) una fila eliminada que el contexto ya rastreaba, y tiene que encontrarla.
    /// </summary>
    [Fact]
    public async Task Restaura_un_documento_de_empresa_eliminado_que_el_contexto_ya_rastreaba()
    {
        Guid documentoId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa del Documento S.L.", "B87654323");
            var tipo = new TipoDocumento("Seguro de responsabilidad civil", 12, aplicaVencimientoAutomatico: true, orden: 1,
                AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
            contexto.Empresas.Add(empresa);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(),
                VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            documento.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            documentoId = documento.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        // La Papelera del mismo circuito ya lo cargó con seguimiento.
        (await contextoRestaurar.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId)).EstaEliminado.Should().BeTrue();
        var handler = new RestaurarDocumentoCommandHandler(
            new DocumentoRepository(contextoRestaurar), new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(),
            contextoRestaurar, contextoRestaurar, AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte(), new PublisherFalso(),
            new TransaccionDeComando(contextoRestaurar));

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documentoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        await using var contextoComprobar = CrearContexto(_tenant);
        (await contextoComprobar.Documentos.SingleAsync(d => d.Id == documentoId)).EstaEliminado.Should().BeFalse();
    }

    /// <summary>
    /// Las lecturas «…Actualizado» de los repositorios reales, que deciden la regla A-1 bajo el candado, devuelven lo que
    /// otra operación confirmó aunque el contexto (uno por circuito en Blazor Server) ya rastreara la instancia: EF no la
    /// repone al materializar otra consulta (revisión Codex de la PR #2104, ronda 1, hallazgo MEDIO).
    /// </summary>
    [Fact]
    public async Task Las_lecturas_actualizadas_de_centro_y_documento_ven_lo_confirmado_por_otra_operacion()
    {
        Guid centroId, centroEliminadoId, documentoId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente del Centro S.L.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa del Centro S.L.", "B87654323");
            var tipo = new TipoDocumento("Seguro de responsabilidad civil", 12, aplicaVencimientoAutomatico: true, orden: 1,
                AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
            contexto.Empresas.AddRange(cliente, empresa);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            var centro = new Centro(cliente.Id, empresa.Id, "Centro con gestión CAE");
            var centroEliminado = new Centro(cliente.Id, empresa.Id, "Centro en la Papelera");
            var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(),
                VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
            contexto.Centros.AddRange(centro, centroEliminado);
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            centroEliminado.MarcarComoEliminado(Guid.NewGuid());
            documento.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            (centroId, centroEliminadoId, documentoId) = (centro.Id, centroEliminado.Id, documento.Id);
        }

        await using var circuito = CrearContexto(_tenant);
        var rastreado = await circuito.Centros.SingleAsync(c => c.Id == centroId);
        var eliminadoRastreado = await circuito.Centros.IgnoreQueryFilters().SingleAsync(c => c.Id == centroEliminadoId);
        var documentoRastreado = await circuito.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId);
        rastreado.GestionCae.Should().Be(CaeManager.Domain.Centros.ModalidadGestionCae.ConGestionCae);

        await using (var otraOperacion = CrearContexto(_tenant))
        {
            (await otraOperacion.Centros.SingleAsync(c => c.Id == centroId)).EstablecerGestionCae(CaeManager.Domain.Centros.ModalidadGestionCae.SinGestionCae);
            (await otraOperacion.Centros.IgnoreQueryFilters().SingleAsync(c => c.Id == centroEliminadoId)).Restaurar();
            (await otraOperacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId)).Restaurar();
            await otraOperacion.SaveChangesAsync();
        }

        // La lectura por Id va primero: ListarActualizadosAsync también releería el Centro restaurado.
        (await new CentroRepository(circuito).ObtenerIncluidoEliminadoActualizadoAsync(centroEliminadoId, _tenant))!
            .EstaEliminado.Should().BeFalse();
        eliminadoRastreado.EstaEliminado.Should().BeFalse();
        var centros = await new CentroRepository(circuito).ListarActualizadosAsync();
        centros.Should().Contain(rastreado);
        rastreado.GestionCae.Should().Be(CaeManager.Domain.Centros.ModalidadGestionCae.SinGestionCae, "la modalidad que decide es la de la base");
        (await new DocumentoRepository(circuito).ObtenerIncluidoEliminadoActualizadoAsync(documentoId, _tenant))!
            .EstaEliminado.Should().BeFalse();
        documentoRastreado.EstaEliminado.Should().BeFalse();
        (await new DocumentoRepository(circuito).ObtenerIncluidoEliminadoActualizadoAsync(documentoId, _otroTenant))
            .Should().BeNull("el Tenant se repone en la consulta");
    }

    /// <summary>
    /// EliminarProyecto no arrastra sus Documentos: desde la Papelera se restaura un Documento cuyo
    /// Proyecto ya está eliminado. La comprobación de cartera resuelve su Cliente empresarial sin el
    /// filtro de borrado lógico, tanto sin restricción como con una cartera que alcanza a ese Cliente.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restaura_un_documento_de_un_proyecto_eliminado(bool conCarteraDelCliente)
    {
        var (documentoId, clienteId) = await SembrarDocumentoDeProyectoEliminadoAsync();

        await using var contextoRestaurar = CrearContexto(_tenant);
        var alcance = conCarteraDelCliente ? new AlcanceDatosServiceFalso(clienteIds: [clienteId]) : new AlcanceDatosServiceFalso();
        var handler = new RestaurarDocumentoCommandHandler(
            new DocumentoRepository(contextoRestaurar), new TenantActualAmbiental { TenantId = _tenant }, alcance, contextoRestaurar, contextoRestaurar, AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte(), new PublisherFalso(),
            new TransaccionDeComando(contextoRestaurar));

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documentoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Documentos.SingleAsync(d => d.Id == documentoId)).EstaEliminado.Should().BeFalse();
    }

    /// <summary>
    /// Mismo Documento de Proyecto eliminado, con la cartera de OTRO Cliente empresarial del mismo
    /// Tenant: responde como inexistente (el mismo código que un Id que no existe) y sigue eliminado.
    /// </summary>
    [Fact]
    public async Task Un_documento_de_un_proyecto_eliminado_fuera_de_la_cartera_no_se_restaura()
    {
        var (documentoId, _) = await SembrarDocumentoDeProyectoEliminadoAsync();

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarDocumentoCommandHandler(
            new DocumentoRepository(contextoRestaurar), new TenantActualAmbiental { TenantId = _tenant },
            new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]), contextoRestaurar, contextoRestaurar, AltaAcreditacionesDePrueba.Con(contextoRestaurar), new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte(), new PublisherFalso(),
            new TransaccionDeComando(contextoRestaurar));

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documentoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        (await contextoRestaurar.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId)).EstaEliminado.Should().BeTrue();
    }

    private async Task<(Guid DocumentoId, Guid ClienteId)> SembrarDocumentoDeProyectoEliminadoAsync()
    {
        Guid documentoId, clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente del Proyecto S.A.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa del Proyecto S.L.", "B87654323");
            contexto.Empresas.AddRange(cliente, empresa);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro del Proyecto");
            var tipo = new TipoDocumento("Plan de seguridad de la obra", null, false, 1, AmbitoAplicacion.Proyecto);
            contexto.Centros.Add(centro);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();

            var proyecto = Proyecto.Crear(cliente.Id, centro.Id, "Obra de la nave", new DateOnly(2026, 10, 1), null, null);
            contexto.Proyectos.Add(proyecto);
            await contexto.SaveChangesAsync();

            var documento = Documento.DeProyecto(
                proyecto.Id, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();

            documento.MarcarComoEliminado(Guid.NewGuid());
            proyecto.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            documentoId = documento.Id;
            clienteId = cliente.Id;
        }

        return (documentoId, clienteId);
    }

    [Fact]
    public async Task Un_documento_eliminado_de_otro_tenant_no_se_restaura()
    {
        Guid documentoId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = new Empresa("Empresa del Documento Ajeno S.L.", "B87654323");
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ajeno", "Documento", "12345678Z");
            contexto.Trabajadores.Add(trabajador);

            var tipoDocumento = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();

            var documento = Documento.DeTrabajador(
                trabajador.Id, tipoDocumento.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            documento.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            documentoId = documento.Id;
        }

        await using var contextoAtacante = CrearContexto(_otroTenant);
        var handler = new RestaurarDocumentoCommandHandler(
            new DocumentoRepository(contextoAtacante), new TenantActualAmbiental { TenantId = _otroTenant }, new AlcanceDatosServiceFalso(),
            contextoAtacante, contextoAtacante, AltaAcreditacionesDePrueba.Con(contextoAtacante), new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte(), new PublisherFalso(),
            new TransaccionDeComando(contextoAtacante));

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documentoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
    }

    [Fact]
    public async Task No_hace_nada_si_la_entidad_no_estaba_eliminada()
    {
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Nunca Eliminado S.L.", "B12345674", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarClienteCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar());

        var resultado = await handler.Handle(new RestaurarClienteCommand(clienteId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
    }

    // ---- Listados 5/7 (decisión D6, 2026-10-08): Subcontrata, Vehículo, Proyecto y Gestión ----

    private sealed record Sembrado(Guid ClienteId, Guid EmpresaId, Guid CentroId, Guid SubcontrataId, Guid VehiculoId, Guid ProyectoId, Guid GestionId);

    /// <summary>
    /// Una de cada, ya eliminadas, en <paramref name="tenantId"/>. El Vehículo es de la Empresa; la
    /// Gestión, de un Trabajador de esa Empresa en el Centro del Cliente empresarial.
    /// </summary>
    private async Task<Sembrado> SembrarEliminadosAsync(Guid tenantId)
    {
        await using var contexto = CrearContexto(tenantId);
        var quien = Guid.NewGuid();

        var cliente = Empresa.CrearComoCliente("Cliente Listados S.A.", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa Listados S.L.", "B87654323");
        var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Listados S.L.", "B10380210", "Gestionada");
        contexto.Empresas.AddRange(cliente, empresa, subcontrata);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Listados");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Restaurar", "Gestión", "77189989B");
        var tipo = new TipoDocumento("Tipo Listados", null, false, 1, AmbitoAplicacion.Trabajador);
        var vehiculo = Vehiculo.DeEmpresa(empresa.Id, "Furgón", "Transit", "1234ABC");
        contexto.Centros.Add(centro);
        contexto.Trabajadores.Add(trabajador);
        contexto.TiposDocumento.Add(tipo);
        contexto.Vehiculos.Add(vehiculo);
        await contexto.SaveChangesAsync();

        var proyecto = Proyecto.Crear(cliente.Id, centro.Id, "Proyecto Listados", new DateOnly(2026, 10, 1), null, null);
        var gestion = new Gestion(trabajador.Id, centro.Id, tipo.Id);
        contexto.Proyectos.Add(proyecto);
        contexto.Gestiones.Add(gestion);
        await contexto.SaveChangesAsync();

        subcontrata.MarcarComoEliminado(quien);
        vehiculo.MarcarComoEliminado(quien);
        proyecto.MarcarComoEliminado(quien);
        gestion.MarcarComoEliminado(quien);
        await contexto.SaveChangesAsync();

        return new Sembrado(cliente.Id, empresa.Id, centro.Id, subcontrata.Id, vehiculo.Id, proyecto.Id, gestion.Id);
    }

    private async Task<(bool Subcontrata, bool Vehiculo, bool Proyecto, bool Gestion)> SiguenEliminadosAsync(Sembrado s)
    {
        await using var contexto = CrearContexto(_tenant);
        return (
            (await contexto.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == s.SubcontrataId)).EstaEliminado,
            (await contexto.Vehiculos.IgnoreQueryFilters().SingleAsync(v => v.Id == s.VehiculoId)).EstaEliminado,
            (await contexto.Proyectos.IgnoreQueryFilters().SingleAsync(p => p.Id == s.ProyectoId)).EstaEliminado,
            (await contexto.Gestiones.IgnoreQueryFilters().SingleAsync(g => g.Id == s.GestionId)).EstaEliminado);
    }

    private static async Task<(Result Subcontrata, Result Vehiculo, Result Proyecto, Result Gestion)> RestaurarLosCuatroAsync(
        CaeManagerDbContext contexto, Guid tenantId, AlcanceDatosServiceFalso alcance, Sembrado s)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        return (
            await new RestaurarSubcontrataCommandHandler(contexto, tenant, alcance, contexto, new LimiteEmpresaPropiaSinAplicar(), new CaeManager.Infrastructure.Persistence.Repositories.RelacionEmpresarialRepository(contexto), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia).Handle(new RestaurarSubcontrataCommand(s.SubcontrataId), CancellationToken.None),
            await new RestaurarVehiculoCommandHandler(contexto, tenant, alcance, contexto, contexto, new LimiteEmpresaPropiaSinAplicar(), new InvalidadorAlcanceInerte()).Handle(new RestaurarVehiculoCommand(s.VehiculoId), CancellationToken.None),
            await new RestaurarProyectoCommandHandler(contexto, tenant, alcance, contexto).Handle(new RestaurarProyectoCommand(s.ProyectoId), CancellationToken.None),
            await new RestaurarGestionCommandHandler(contexto, tenant, alcance, contexto).Handle(new RestaurarGestionCommand(s.GestionId), CancellationToken.None));
    }

    [Fact]
    public async Task Restaura_subcontrata_vehiculo_proyecto_y_gestion_eliminados()
    {
        var s = await SembrarEliminadosAsync(_tenant);
        (await SiguenEliminadosAsync(s)).Should().Be((true, true, true, true), "control positivo: los cuatro parten eliminados");

        await using var contexto = CrearContexto(_tenant);
        var r = await RestaurarLosCuatroAsync(contexto, _tenant, new AlcanceDatosServiceFalso(), s);

        r.Subcontrata.EsExitoso.Should().BeTrue();
        r.Vehiculo.EsExitoso.Should().BeTrue();
        r.Proyecto.EsExitoso.Should().BeTrue();
        r.Gestion.EsExitoso.Should().BeTrue();
        (await SiguenEliminadosAsync(s)).Should().Be((false, false, false, false));

        // Vuelven a verse por el filtro global, que es lo que leen los listados.
        (await contexto.Empresas.AnyAsync(e => e.Id == s.SubcontrataId)).Should().BeTrue();
        (await contexto.Vehiculos.AnyAsync(v => v.Id == s.VehiculoId)).Should().BeTrue();
        (await contexto.Proyectos.AnyAsync(p => p.Id == s.ProyectoId)).Should().BeTrue();
        (await contexto.Gestiones.AnyAsync(g => g.Id == s.GestionId)).Should().BeTrue();
    }

    /// <summary>
    /// Los diálogos de Vehículos, Proyectos y Gestiones prometen «recuperarlo desde Auditoría». La
    /// promesa solo es verdad si la consulta de Auditoría marca esas filas como restaurables: estar en
    /// <c>EntidadesRestaurables</c> no basta, hace falta además el cruce con «sigue eliminada hoy».
    /// </summary>
    [Fact]
    public async Task Auditoria_ofrece_restaurar_vehiculo_proyecto_y_gestion_mientras_siguen_eliminados_y_deja_de_ofrecerlo_al_restaurarlos()
    {
        var s = await SembrarEliminadosAsync(_tenant);
        (string Tipo, Guid Id)[] bajas = [("Vehiculo", s.VehiculoId), ("Proyecto", s.ProyectoId), ("Gestion", s.GestionId)];

        // La siembra no pasa por AuditoriaInterceptor: se escribe la fila que él habría dejado.
        await using (var contexto = CrearContexto(_tenant))
        {
            foreach (var (tipo, id) in bajas)
                contexto.RegistrosAuditoria.Add(new RegistroAuditoria(
                    tipo, id, "Modificado", null, """{"EstaEliminado":true}""", usuarioId: null, tipoActor: TipoActorAuditoria.Desconocido));
            await contexto.SaveChangesAsync();
        }

        (await RestaurablesSegunAuditoriaAsync(bajas.Select(b => b.Id))).Should().BeEquivalentTo(bajas.Select(b => b.Id));

        await using (var contexto = CrearContexto(_tenant))
            await RestaurarLosCuatroAsync(contexto, _tenant, new AlcanceDatosServiceFalso(), s);

        (await RestaurablesSegunAuditoriaAsync(bajas.Select(b => b.Id))).Should().BeEmpty(
            "la fila de auditoría es historia: restaurada la entidad, ya no hay nada que ofrecer");
    }

    private async Task<List<Guid>> RestaurablesSegunAuditoriaAsync(IEnumerable<Guid> ids)
    {
        await using var contexto = CrearContexto(_tenant);
        var handler = new ObtenerAuditoriaQueryHandler(
            contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto,
            new TenantActualAmbiental { TenantId = _tenant },
            new CurrentUserServiceFalso(rol: "Administrador"), new InvalidadorAlcanceInerte(), []);

        var pagina = await handler.Handle(new ObtenerAuditoriaQuery(EntidadTipo: null, UsuarioId: null, Pagina: 1, TamanoPagina: 200), CancellationToken.None);

        return pagina.Elementos.Where(r => ids.Contains(r.EntidadId) && r.PuedeRestaurar).Select(r => r.EntidadId).ToList();
    }

    [Fact]
    public async Task Un_proyecto_cuyo_nombre_tomo_otro_mientras_estaba_eliminado_no_se_restaura_y_lo_dice()
    {
        var s = await SembrarEliminadosAsync(_tenant);

        await using (var contexto = CrearContexto(_tenant))
        {
            contexto.Proyectos.Add(Proyecto.Crear(s.ClienteId, s.CentroId, "Proyecto Listados", new DateOnly(2026, 10, 2), null, null));
            await contexto.SaveChangesAsync();
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var resultado = await new RestaurarProyectoCommandHandler(
                contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar)
            .Handle(new RestaurarProyectoCommand(s.ProyectoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Proyecto.NombreDuplicado");
        (await SiguenEliminadosAsync(s)).Proyecto.Should().BeTrue();
    }

    [Fact]
    public async Task Fuera_de_la_cartera_no_se_restaura_ninguno_de_los_cuatro()
    {
        // Mismo Tenant, sin autoridad: la cartera es otro Cliente empresarial, otra Empresa, otro
        // Centro y otra Subcontrata. Cada comando decide por la misma coordenada que su baja.
        var s = await SembrarEliminadosAsync(_tenant);
        var ajeno = (IReadOnlyList<Guid>)[Guid.NewGuid()];
        var alcance = new AlcanceDatosServiceFalso(clienteIds: ajeno, centroIds: ajeno, empresaIds: ajeno, subcontrataIds: ajeno);

        await using var contexto = CrearContexto(_tenant);
        var r = await RestaurarLosCuatroAsync(contexto, _tenant, alcance, s);

        r.Subcontrata.Error.Codigo.Should().Be("Subcontrata.NoEncontrada");
        r.Vehiculo.Error.Codigo.Should().Be("Vehiculo.NoEncontrado");
        r.Proyecto.Error.Codigo.Should().Be("Proyecto.NoEncontrado");
        r.Gestion.Error.Codigo.Should().Be("Gestion.NoEncontrada");
        (await SiguenEliminadosAsync(s)).Should().Be((true, true, true, true), "sin autoridad, ninguna restauración debe ejecutarse");
    }

    [Fact]
    public async Task Con_la_cartera_justa_se_restauran_los_cuatro()
    {
        // El positivo del caso anterior con las mismas listas, ahora con los ids correctos: sin él,
        // «fuera de la cartera» pasaría también si los comandos rechazaran cualquier cartera acotada.
        var s = await SembrarEliminadosAsync(_tenant);
        var alcance = new AlcanceDatosServiceFalso(
            clienteIds: [s.ClienteId], centroIds: [s.CentroId], empresaIds: [s.EmpresaId], subcontrataIds: [s.SubcontrataId]);

        await using var contexto = CrearContexto(_tenant);
        var r = await RestaurarLosCuatroAsync(contexto, _tenant, alcance, s);

        new[] { r.Subcontrata, r.Vehiculo, r.Proyecto, r.Gestion }.Should().OnlyContain(x => x.EsExitoso);
        (await SiguenEliminadosAsync(s)).Should().Be((false, false, false, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_gestor_cae_con_cartera_universal_elimina_un_vehiculo_cuya_empresa_ya_esta_eliminada_y_lo_restaura_despues_que_a_ella(
        bool deEmpresaSubcontratista)
    {
        var gestor = Guid.NewGuid();
        Guid vehiculoId;
        Guid empresaId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var empresa = deEmpresaSubcontratista
                ? Empresa.CrearComoSubcontrata("Empresa subcontratista del vehículo", null, "Gestionada")
                : new Empresa("Empresa del vehículo");
            var vehiculo = deEmpresaSubcontratista
                ? Vehiculo.DeSubcontrata(empresa.Id, "Furgón", "Transit", "1234ABC")
                : Vehiculo.DeEmpresa(empresa.Id, "Furgón", "Transit", "1234ABC");
            contexto.Empresas.Add(empresa);
            contexto.Vehiculos.Add(vehiculo);
            AsignarCartera(contexto, gestor);
            await contexto.SaveChangesAsync();

            empresa.MarcarComoEliminado(gestor);
            await contexto.SaveChangesAsync();
            vehiculoId = vehiculo.Id;
            empresaId = empresa.Id;
        }

        (await EliminarVehiculoComoGestorAsync(vehiculoId, gestor)).EsExitoso.Should().BeTrue();

        await using var contextoRestaurar = CrearContexto(_tenant);
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        var alcance = AlcanceDelGestor(contextoRestaurar, UsuarioGestor(gestor), tenant);
        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcance.ObtenerVehiculoIdsVisiblesAsync()).Should().NotContain(vehiculoId);

        var restaurar = new RestaurarVehiculoCommandHandler(contextoRestaurar, tenant, alcance, contextoRestaurar, contextoRestaurar, new LimiteEmpresaPropiaSinAplicar(), new InvalidadorAlcanceInerte());
        (await restaurar.Handle(new RestaurarVehiculoCommand(vehiculoId), default)).Error.Codigo
            .Should().Be("Vehiculo.EmpresaEliminada", "lo alcanza, pero una Empresa eliminada no tiene Vehículos activos");
        (await contextoRestaurar.Vehiculos.AnyAsync(v => v.Id == vehiculoId)).Should().BeFalse();

        await using (var contexto = CrearContexto(_tenant))
        {
            (await contexto.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == empresaId)).Restaurar();
            await contexto.SaveChangesAsync();
        }

        (await restaurar.Handle(new RestaurarVehiculoCommand(vehiculoId), default)).EsExitoso.Should().BeTrue();
        (await contextoRestaurar.Vehiculos.AnyAsync(v => v.Id == vehiculoId)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_gestor_cae_que_no_puede_eliminar_el_vehiculo_tampoco_puede_restaurarlo_ni_distinguirlo_de_un_id_inexistente(
        bool deEmpresaSubcontratista)
    {
        var gestorConCartera = Guid.NewGuid();
        var gestorDeOtroClienteEmpresarial = Guid.NewGuid();
        Guid vehiculoId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial del vehículo", "B12345674", false, null, null);
            var otroClienteEmpresarial = Empresa.CrearComoCliente("Otro cliente empresarial", "B87654323", false, null, null);
            var empresa = deEmpresaSubcontratista
                ? Empresa.CrearComoSubcontrata("Empresa subcontratista", null, "Gestionada")
                : Empresa.CrearComoContraparte("Empresa contraparte del vehículo", "B10380194");
            contexto.Empresas.AddRange(clienteEmpresarial, otroClienteEmpresarial, empresa);
            await contexto.SaveChangesAsync();

            var vehiculo = deEmpresaSubcontratista
                ? Vehiculo.DeSubcontrata(empresa.Id, "Camión", "Modelo", "1234ABC")
                : Vehiculo.DeEmpresa(empresa.Id, "Camión", "Modelo", "1234ABC");
            if (deEmpresaSubcontratista)
            {
                contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(
                    empresa.Id, clienteEmpresarial.Id, DateTime.UtcNow, DateTime.UtcNow));
            }
            else
            {
                contexto.Centros.Add(new Centro(clienteEmpresarial.Id, empresa.Id, "Centro de Trabajo del vehículo"));
            }

            contexto.Vehiculos.Add(vehiculo);
            AsignarCartera(contexto, gestorConCartera, clienteEmpresarial.Id);
            AsignarCartera(contexto, gestorDeOtroClienteEmpresarial, otroClienteEmpresarial.Id);
            await contexto.SaveChangesAsync();
            vehiculoId = vehiculo.Id;
        }

        (await EliminarVehiculoComoGestorAsync(vehiculoId, gestorDeOtroClienteEmpresarial)).Error.Codigo
            .Should().Be("Vehiculo.NoEncontrado");
        (await EliminarVehiculoComoGestorAsync(vehiculoId, gestorConCartera)).EsExitoso.Should().BeTrue();

        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await using (var contexto = CrearContexto(_tenant))
        {
            var alcance = AlcanceDelGestor(contexto, UsuarioGestor(gestorDeOtroClienteEmpresarial), tenant);
            var restaurar = new RestaurarVehiculoCommandHandler(contexto, tenant, alcance, contexto, contexto, new LimiteEmpresaPropiaSinAplicar(), new InvalidadorAlcanceInerte());
            var fueraDeCartera = await restaurar.Handle(new RestaurarVehiculoCommand(vehiculoId), default);
            var inexistente = await restaurar.Handle(new RestaurarVehiculoCommand(Guid.NewGuid()), default);

            fueraDeCartera.EsFallido.Should().BeTrue();
            inexistente.Error.Codigo.Should().Be("Vehiculo.NoEncontrado");
            fueraDeCartera.Error.Codigo.Should().Be(inexistente.Error.Codigo);
            fueraDeCartera.Error.Mensaje.Should().Be(inexistente.Error.Mensaje);
            (await contexto.Vehiculos.IgnoreQueryFilters().AsNoTracking().SingleAsync(v => v.Id == vehiculoId))
                .EstaEliminado.Should().BeTrue();
        }

        await using var contextoAutorizado = CrearContexto(_tenant);
        var alcanceAutorizado = AlcanceDelGestor(contextoAutorizado, UsuarioGestor(gestorConCartera), tenant);
        var restaurarAutorizado = new RestaurarVehiculoCommandHandler(
            contextoAutorizado, tenant, alcanceAutorizado, contextoAutorizado, contextoAutorizado, new LimiteEmpresaPropiaSinAplicar(), new InvalidadorAlcanceInerte());
        (await restaurarAutorizado.Handle(new RestaurarVehiculoCommand(vehiculoId), default)).EsExitoso.Should().BeTrue();
        (await contextoAutorizado.Vehiculos.AnyAsync(v => v.Id == vehiculoId)).Should().BeTrue();
    }

    private void AsignarCartera(CaeManagerDbContext contexto, Guid gestor, Guid? clienteEmpresarialId = null)
    {
        var ahora = DateTime.UtcNow;
        var operacion = clienteEmpresarialId is { } id
            ? AsignacionOperacion.Interna(_tenant, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(id), ahora, null, ahora)
            : AsignacionOperacion.Raiz(_tenant, ServicioCae.Outbound, ahora, ahora);
        contexto.AsignacionesOperacion.Add(operacion);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(operacion, gestor, AmbitoAsignacion.Universal, ahora, null, ahora));
    }

    private CurrentUserServiceFalso UsuarioGestor(Guid gestor) => new(gestor, Roles.GestorCae, tenantOrigenId: _tenant);

    private static AlcanceDatosService AlcanceDelGestor(CaeManagerDbContext contexto, CurrentUserServiceFalso usuario, ITenantActual tenant) =>
        new(contexto, usuario, tenant, new SesionPrivilegiadaAusente());

    private async Task<Result> EliminarVehiculoComoGestorAsync(Guid vehiculoId, Guid gestor)
    {
        await using var contexto = CrearContexto(_tenant);
        var usuario = UsuarioGestor(gestor);
        var alcance = AlcanceDelGestor(contexto, usuario, new TenantActualAmbiental { TenantId = _tenant });
        var eliminar = new EliminarVehiculoCommandHandler(new VehiculoRepository(contexto), alcance, contexto, usuario);
        return await eliminar.Handle(new EliminarVehiculoCommand(vehiculoId), default);
    }

    [Fact]
    public async Task Desde_otro_tenant_no_se_restaura_ninguno_de_los_cuatro()
    {
        var s = await SembrarEliminadosAsync(_tenant);

        await using var contextoAtacante = CrearContexto(_otroTenant);
        var r = await RestaurarLosCuatroAsync(contextoAtacante, _otroTenant, new AlcanceDatosServiceFalso(), s);

        new[] { r.Subcontrata, r.Vehiculo, r.Proyecto, r.Gestion }.Should().OnlyContain(x => x.EsFallido);
        (await SiguenEliminadosAsync(s)).Should().Be((true, true, true, true));
    }

    [Fact]
    public async Task Una_empresa_que_no_es_subcontrata_no_se_restaura_con_el_comando_de_subcontratas()
    {
        // Sin esta guarda, RestaurarSubcontrataCommand restauraría un Cliente empresarial eliminado
        // con el alcance de Subcontratas, saltándose la cartera que exige RestaurarClienteCommand.
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("No Soy Subcontrata S.A.", "B12345674", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();
            cliente.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        await using var contextoRestaurar = CrearContexto(_tenant);
        var handler = new RestaurarSubcontrataCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar, new LimiteEmpresaPropiaSinAplicar(), new CaeManager.Infrastructure.Persistence.Repositories.RelacionEmpresarialRepository(contextoRestaurar), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);

        var resultado = await handler.Handle(new RestaurarSubcontrataCommand(clienteId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        (await contextoRestaurar.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == clienteId)).EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Restaura_una_verificacion_externa_eliminada_y_no_la_de_otro_tenant()
    {
        Guid verificacionId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente de la Verificacion S.L.", "B12345674", false, null, null);
            var subcontrata = new Empresa("Subcontrata de la Verificacion S.L.", "B87654323");
            var tipo = new TipoDocumento("Registro de verificacion", null, false, 1, AmbitoAplicacion.Empresa);
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(subcontrata);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, subcontrata.Id, "Centro de la verificacion");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var verificacion = new CaeManager.Domain.Subcontratas.VerificacionExternaSubcontrata(
                subcontrata.Id, centro.Id, tipo.Id, new DateOnly(2026, 1, 1),
                CaeManager.Domain.Subcontratas.ResultadoVerificacionExterna.Valido, Guid.NewGuid());
            contexto.VerificacionesExternaSubcontrata.Add(verificacion);
            await contexto.SaveChangesAsync();
            verificacion.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
            verificacionId = verificacion.Id;
        }

        await using (var contextoAtacante = CrearContexto(_otroTenant))
        {
            var ajeno = await new RestaurarVerificacionExternaSubcontrataCommandHandler(
                contextoAtacante, new TenantActualAmbiental { TenantId = _otroTenant }, new AlcanceDatosServiceFalso(), contextoAtacante)
                .Handle(new RestaurarVerificacionExternaSubcontrataCommand(verificacionId), CancellationToken.None);
            ajeno.EsFallido.Should().BeTrue();
        }

        await using var contextoRestaurar = CrearContexto(_tenant);

        // Sin gestión de esa Subcontrata (solo lectura) tampoco se restaura: borrar y deshacer son un acto de gestión.
        var sinGestion = await new RestaurarVerificacionExternaSubcontrataCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant },
            new AlcanceDatosServiceFalso(subcontrataIds: [], subcontrataIdsParaGestion: []), contextoRestaurar)
            .Handle(new RestaurarVerificacionExternaSubcontrataCommand(verificacionId), CancellationToken.None);
        sinGestion.EsFallido.Should().BeTrue();

        var resultado = await new RestaurarVerificacionExternaSubcontrataCommandHandler(
            contextoRestaurar, new TenantActualAmbiental { TenantId = _tenant }, new AlcanceDatosServiceFalso(), contextoRestaurar)
            .Handle(new RestaurarVerificacionExternaSubcontrataCommand(verificacionId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await contextoRestaurar.VerificacionesExternaSubcontrata.SingleAsync(v => v.Id == verificacionId)).EstaEliminado.Should().BeFalse();
    }

    private CaeManagerDbContext CrearContexto(Guid tenantId, PerdidaDeRespuestaDelCommit? perdida = null,
        CancelacionTrasConfirmar? cancelacion = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) npgsql.EnableRetryOnFailure(1);
            });
        // La recuperación de una confirmación usa de testigo la fila de auditoría, como en la aplicación.
        if (perdida is not null)
            options.AddInterceptors(perdida, new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(Guid.NewGuid()))));
        if (cancelacion is not null)
            options.AddInterceptors(cancelacion);
        options.AddInterceptors(new TenantSelladoInterceptor(tenantActual));

        return new CaeManagerDbContext(options.Options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
