using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionesSinRespuesta;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Reclamaciones;

/// <summary>
/// "Sin respuesta" como estado derivado (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 16.4): lo que
/// se comprueba aquí es que la condición se calcula bien contra los mensajes
/// reales del hilo, y que nadie aparece marcado sin motivo.
/// </summary>
public class ReclamacionesSinRespuestaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Una_reclamacion_antigua_sin_entrante_posterior_aparece_como_sin_respuesta()
    {
        var (clienteId, _) = await SembrarReclamacionAsync(
            "Sin Respuesta S.L.", "B10380186", diasAtras: 10, conRespuestaDelCliente: false, totalDocumentos: 2);

        var resultado = await EjecutarAsync();

        var fila = resultado.Should().ContainSingle().Which;
        fila.TitularId.Should().Be(clienteId);
        fila.TotalDocumentos.Should().Be(2);
        fila.DiasTranscurridos.Should().BeGreaterThanOrEqualTo(10);
    }

    [Fact]
    public async Task Si_el_cliente_contesto_en_el_mismo_hilo_deja_de_aparecer()
    {
        await SembrarReclamacionAsync(
            "Contestó S.L.", "B10380194", diasAtras: 10, conRespuestaDelCliente: true, totalDocumentos: 1);

        var resultado = await EjecutarAsync();

        resultado.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_reclamacion_reciente_todavia_no_cuenta_como_sin_respuesta()
    {
        await SembrarReclamacionAsync(
            "Recién Reclamado S.L.", "B12345674", diasAtras: 2, conRespuestaDelCliente: false, totalDocumentos: 1);

        var resultado = await EjecutarAsync();

        resultado.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_reclamacion_sin_conversacion_nunca_aparece()
    {
        // Salió por IEmailService (sin buzón conectado): no hay hilo donde mirar,
        // así que afirmar "sin respuesta" sería inventárselo.
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Sin Conversación S.L.", "B87654323", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();

            contexto.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                cliente.Id, Guid.NewGuid(), "portal@cliente.local", DateTime.UtcNow.AddDays(-30), [Guid.NewGuid()]));
            await contexto.SaveChangesAsync();
        }

        var resultado = await EjecutarAsync();

        resultado.Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_pedido_a_una_Empresa_de_sus_Trabajadores_y_lo_pedido_de_la_propia_Empresa_son_dos_pendientes()
    {
        // Hallazgo de la revisión de la PR #1454: las dos llevan titular Empresa, y agrupar solo por titular escondía una.
        var fechaEnvio = DateTime.UtcNow.AddDays(-10);
        Guid empresaId;
        Guid deTrabajadoresId;
        await using (var contexto = CrearContexto())
        {
            var empresa = new Empresa("Contratista Doble S.L.", "B87654323");
            var trabajador = Domain.Trabajadores.Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", "00000000T");
            var tipo = new Domain.Documentos.TipoDocumento("Ficha de riesgos", null, false, 1, Domain.Documentos.AmbitoAplicacion.Trabajador);
            contexto.Empresas.Add(empresa);
            contexto.Trabajadores.Add(trabajador);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();

            var deEmpresa = ReclamacionDocumental.ParaEmpresa(
                empresa.Id, Guid.NewGuid(), "agenda@contratista.local", fechaEnvio, [Guid.NewGuid()], ConversacionSinRespuesta(contexto, fechaEnvio));
            var deTrabajadores = ReclamacionDocumental.ParaEmpresaEmpleadora(
                empresa.Id, Guid.NewGuid(), "agenda@contratista.local", fechaEnvio.AddMinutes(1), [],
                ConversacionSinRespuesta(contexto, fechaEnvio),
                [new DocumentoQueFaltaPedido(tipo.Id, trabajador.Id)]);
            contexto.ReclamacionesDocumentales.AddRange(deEmpresa, deTrabajadores);
            await contexto.SaveChangesAsync();
            empresaId = empresa.Id;
            deTrabajadoresId = deTrabajadores.Id;
        }

        var resultado = await EjecutarAsync();

        resultado.Should().HaveCount(2);
        resultado.Should().OnlyContain(r => r.TitularId == empresaId);
        resultado.Single(r => r.ReclamacionId == deTrabajadoresId).EmpresaEmpleadora
            .Should().Be(new DestinoDeReclamacionEnviadaDto(null, true), "sin Delegación va a la agenda de la Empresa");
        resultado.Single(r => r.ReclamacionId != deTrabajadoresId).EmpresaEmpleadora.Should().BeNull();
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(2, false)]
    public async Task El_aviso_del_Cliente_empresarial_depende_del_ultimo_envio_con_conversacion(
        int diasAtras, bool conRespuesta)
    {
        var (id, _) = await SembrarReclamacionAsync("Empresa de prueba", "B00000000", 20, false, 1);
        await using (var contexto = CrearContexto())
        {
            var fecha = DateTime.UtcNow.AddDays(-diasAtras);
            var hilo = new Conversacion("Segundo envío", id);
            hilo.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo,
                "origen@example.test", "<p>Documentación</p>", fecha);
            if (conRespuesta)
                hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
                    "destino@example.test", "<p>Recibido</p>", fecha.AddDays(1));
            contexto.Conversaciones.Add(hilo);
            contexto.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                id, Guid.NewGuid(), "destino@example.test", fecha, [Guid.NewGuid()], hilo.Id));
            await contexto.SaveChangesAsync();
        }

        (await EjecutarAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_ultimo_envio_a_la_Empresa_en_plazo_sustituye_al_anterior_del_mismo_destino()
    {
        await using (var contexto = CrearContexto())
        {
            var empresa = new Empresa("Empresa de prueba", "B00000000");
            var tipo = new Domain.Documentos.TipoDocumento("Seguro", null, false, 1, Domain.Documentos.AmbitoAplicacion.Empresa);
            contexto.Empresas.Add(empresa);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            foreach (var dias in new[] { 20, 2 })
            {
                var fecha = DateTime.UtcNow.AddDays(-dias);
                contexto.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaEmpresa(
                    empresa.Id, Guid.NewGuid(), "agenda@example.test", fecha, [],
                    ConversacionSinRespuesta(contexto, fecha), [new DocumentoQueFaltaPedido(tipo.Id, null)]));
            }
            await contexto.SaveChangesAsync();
        }

        (await EjecutarAsync()).Should().BeEmpty();
    }

    private static Guid ConversacionSinRespuesta(CaeManagerDbContext contexto, DateTime fechaEnvio)
    {
        var conversacion = new Conversacion("Documentación pendiente", null);
        conversacion.AgregarMensaje(
            DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@buzon.local", "<p>Reclamación</p>", fechaEnvio);
        contexto.Conversaciones.Add(conversacion);
        return conversacion.Id;
    }

    private async Task<(Guid ClienteId, Guid ConversacionId)> SembrarReclamacionAsync(
        string razonSocial, string cif, int diasAtras, bool conRespuestaDelCliente, int totalDocumentos)
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente(razonSocial, cif, false, null, null);
        contexto.Empresas.Add(cliente);
        await contexto.SaveChangesAsync();

        var fechaEnvio = DateTime.UtcNow.AddDays(-diasAtras);

        var conversacion = new Conversacion($"Documentación pendiente de {razonSocial}", cliente.Id);
        conversacion.AgregarMensaje(
            DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@buzon.local", "<p>Reclamación</p>", fechaEnvio);

        if (conRespuestaDelCliente)
        {
            conversacion.AgregarMensaje(
                DireccionMensaje.Entrante, CanalConversacion.Correo, "portal@cliente.local", "<p>Recibido</p>",
                fechaEnvio.AddDays(1));
        }

        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var documentoIds = Enumerable.Range(0, totalDocumentos).Select(_ => Guid.NewGuid()).ToList();
        contexto.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
            cliente.Id, Guid.NewGuid(), "portal@cliente.local", fechaEnvio, documentoIds, conversacion.Id));
        await contexto.SaveChangesAsync();

        return (cliente.Id, conversacion.Id);
    }

    private async Task<IReadOnlyList<ReclamacionSinRespuestaDto>> EjecutarAsync()
    {
        await using var lectura = CrearContexto();
        var handler = new ObtenerReclamacionesSinRespuestaQueryHandler(
            lectura, lectura, lectura, new AlcanceDatosServiceFalso(),
            new DestinoDeReclamacionesEnviadasService(lectura, lectura, lectura, lectura, lectura, lectura),
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", tenantOrigenId: _tenant));

        return await handler.Handle(new ObtenerReclamacionesSinRespuestaQuery(), CancellationToken.None);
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
