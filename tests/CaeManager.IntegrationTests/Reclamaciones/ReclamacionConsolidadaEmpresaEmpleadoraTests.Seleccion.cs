using CaeManager.Application.Common;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionDeSeleccion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionAEmpresaEmpleadora;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Reclamaciones;

/// <summary>
/// Reclamar las filas marcadas en un listado (<see cref="ObtenerLoteReclamacionDeSeleccionQuery"/>), con el mismo arnés:
/// PostgreSQL, rol de runtime y RLS real. Dos Clientes empresariales con un Centro cada uno; Ana (Alfa) trabaja en los dos,
/// Bea (Beta) en el Sur y Sara (de Subcontrata) en el Norte. El Norte exige la formación y el Sur, el trabajo en altura.
/// </summary>
public partial class ReclamacionConsolidadaEmpresaEmpleadoraTests
{
    private const string Formacion = "Formación de oficio";
    private const string Altura = "Trabajo en altura";
    private const string SinConfirmarDeAna = "Entrega de equipos";
    private const string CorreoDelCertificado = "certificado@cliente-norte.test";
    private const string CorreoDeEquipos = "equipos@cliente-norte.test";

    private sealed record EscenarioDeSeleccion(
        Guid Tenant, Guid ClienteNorteId, Guid ClienteSurId, Guid AlfaId, Guid BetaId, Guid NorteId, Guid SurId, Guid AnaId, Guid BeaId, Guid SaraId)
    {
        public Guid IdDe(OrigenSeleccionReclamacion origen, bool norte) => origen switch
        {
            OrigenSeleccionReclamacion.Trabajadores => norte ? AnaId : BeaId,
            OrigenSeleccionReclamacion.Empresas => norte ? AlfaId : BetaId,
            OrigenSeleccionReclamacion.Centros => norte ? NorteId : SurId,
            _ => norte ? ClienteNorteId : ClienteSurId,
        };

        /// <summary>Quien solo tiene en su Asignación de Cartera lo del Sur.</summary>
        public AlcanceDatosServiceFalso SoloElSur() => new(
            clienteIds: [ClienteSurId], centroIds: [SurId], empresaIds: [BetaId], trabajadorIds: [BeaId], empresaIdsParaGestion: [BetaId]);
    }

    private async Task<EscenarioDeSeleccion> SembrarSeleccionAsync()
    {
        var tenant = Guid.NewGuid();
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        var c = _propietario;
        var hoy = DiaDeNegocio.Hoy();

        if (await c.ParametrosSistema.SingleOrDefaultAsync() is null)
            c.ParametrosSistema.Add(new ParametroSistema(30, 15));

        var clienteNorte = Empresa.CrearComoCliente("Cliente Norte S.L.", "B12345674", false, null, null);
        var clienteSur = Empresa.CrearComoCliente("Cliente Sur S.L.", "B87654323", false, null, null);
        var alfa = new Empresa("Alfa S.L.", "B11111119");
        var beta = new Empresa("Beta S.L.", "B22222228");
        var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata S.L.", null, "Básico");
        c.Empresas.AddRange(clienteNorte, clienteSur, alfa, beta, subcontrata);
        var certificado = new TipoDocumento("Certificado médico", 12, true, 1, AmbitoAplicacion.Trabajador);
        var formacion = new TipoDocumento(Formacion, 12, true, 2, AmbitoAplicacion.Trabajador);
        var altura = new TipoDocumento(Altura, 12, true, 3, AmbitoAplicacion.Trabajador);
        var equipos = new TipoDocumento(SinConfirmarDeAna, 12, true, 4, AmbitoAplicacion.Trabajador);
        var plan = new TipoDocumento("Plan de prevención", 12, true, 5, AmbitoAplicacion.Empresa);
        c.TiposDocumento.AddRange(certificado, formacion, altura, equipos, plan);
        await c.SaveChangesAsync();

        var norte = new Centro(clienteNorte.Id, alfa.Id, "Centro Norte");
        var sur = new Centro(clienteSur.Id, beta.Id, "Centro Sur");
        var ana = Trabajador.DeEmpresa(alfa.Id, "Ana", "Pérez", "00000000T");
        var bea = Trabajador.DeEmpresa(beta.Id, "Bea", "Ruiz", "00000001R");
        var sara = Trabajador.DeSubcontrata(subcontrata.Id, "Sara", "Mas", "11111111H");
        c.Centros.AddRange(norte, sur);
        c.Trabajadores.AddRange(ana, bea, sara);
        await c.SaveChangesAsync();

        var alta = hoy.AddMonths(-6);
        c.Asignaciones.AddRange(
            new Asignacion(ana.Id, norte.Id, alta), new Asignacion(ana.Id, sur.Id, alta), new Asignacion(bea.Id, sur.Id, alta),
            new Asignacion(sara.Id, norte.Id, alta));
        c.TiposDocumentoCentros.AddRange(
            new TipoDocumentoCentro(formacion.Id, norte.Id, incluido: true), new TipoDocumentoCentro(altura.Id, sur.Id, incluido: true),
            new TipoDocumentoCentro(plan.Id, sur.Id, incluido: true));
        var vence = VigenciaDocumento.VenceEl(hoy.AddDays(10));
        c.Documentos.AddRange(
            Documento.DeTrabajador(ana.Id, certificado.Id, alta, vence), Documento.DeTrabajador(bea.Id, certificado.Id, alta, vence),
            Documento.DeTrabajador(sara.Id, certificado.Id, alta, vence), Documento.DeEmpresa(alfa.Id, plan.Id, alta, vence),
            Documento.DeTrabajador(ana.Id, equipos.Id, alta, VigenciaDocumento.SinConfirmar));
        // En la agenda del Cliente Norte, la entrega de equipos (que solo tiene Ana) es de otra persona.
        var delCertificado = ContactoAgenda.DeCliente(clienteNorte.Id, "Dueña del certificado", CorreoDelCertificado);
        delCertificado.EstablecerTiposDocumento([certificado.Id, formacion.Id]);
        var deEquipos = ContactoAgenda.DeCliente(clienteNorte.Id, "Dueño de los equipos", CorreoDeEquipos);
        deEquipos.EstablecerTiposDocumento([equipos.Id]);
        c.ContactosAgenda.AddRange(delCertificado, deEquipos);
        await c.SaveChangesAsync();

        return new(tenant, clienteNorte.Id, clienteSur.Id, alfa.Id, beta.Id, norte.Id, sur.Id, ana.Id, bea.Id, sara.Id);
    }

    private async Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> LotesDeAsync(
        EscenarioDeSeleccion e, OrigenSeleccionReclamacion origen, IReadOnlyList<Guid> ids, IAlcanceDatosService? alcance = null) =>
        await new Arnes(Runtime(e.Tenant), alcance ?? new AlcanceDatosServiceFalso())
            .DeSeleccion.Handle(new ObtenerLoteReclamacionDeSeleccionQuery(origen, ids), CancellationToken.None);

    private static List<string> SinFechaDe(IEnumerable<LoteReclamacionAgrupadoDto> lotes, Guid trabajadorId) =>
        [.. lotes.SelectMany(l => l.PendientesSinFecha ?? []).Where(p => p.TrabajadorId == trabajadorId).Select(p => p.TipoDocumentoNombre)];

    private static List<Guid?> ConDocumentos(IEnumerable<LoteReclamacionAgrupadoDto> lotes) =>
        [.. lotes.SelectMany(l => l.Documentos).Select(d => d.TrabajadorId).OfType<Guid>().Distinct().Cast<Guid?>()];

    [Fact]
    public async Task De_varios_Trabajadores_marcados_sale_un_lote_por_destinatario_con_lo_suyo()
    {
        var e = await SembrarSeleccionAsync();

        var lotes = await LotesDeAsync(e, OrigenSeleccionReclamacion.Trabajadores, [e.AnaId, e.SaraId, e.AnaId]);

        lotes.Select(l => l.TitularId).Should().Equal([e.AlfaId, e.ClienteNorteId],
            "lo de una Trabajadora de Empresa va a la Empresa que la emplea y lo de una de Subcontrata, al Cliente empresarial");
        ConDocumentos(lotes).Should().BeEquivalentTo([(Guid?)e.AnaId, e.SaraId]);
        SinFechaDe(lotes, e.AnaId).Should().BeEquivalentTo(Formacion, Altura, SinConfirmarDeAna);
        SinFechaDe(lotes, e.SaraId).Should().Equal(Formacion);
        SinFechaDe(lotes, e.BeaId).Should().BeEmpty("Bea no está marcada");
    }

    [Fact]
    public async Task Un_cambio_de_correo_en_la_agenda_entre_revision_y_envio_detiene_el_lote()
    {
        var e = await SembrarSeleccionAsync();
        var conversacion = await SembrarBuzonYConversacionAsync(e.Tenant, e.AlfaId);
        var arnes = new Arnes(Runtime(e.Tenant), new AlcanceDatosServiceFalso(), conversacion);
        var lotes = await arnes.DeSeleccion.Handle(
            new ObtenerLoteReclamacionDeSeleccionQuery(OrigenSeleccionReclamacion.Trabajadores, [e.AnaId, e.SaraId]), default);
        var lote = lotes.Single(l => l.TitularId == e.ClienteNorteId);
        var confirmado = lote.Destinatarios!.Single();
        using (AmbitoTenantExplicito.Establecer(e.Tenant))
        {
            var contacto = await _propietario.ContactosAgenda.SingleAsync(c => c.Id == confirmado.ContactoId);
            contacto.Actualizar(contacto.Nombre, "nuevo@cliente-norte.test", null, null, false, false, false);
            await _propietario.SaveChangesAsync();
        }

        var pedido = new EnviarReclamacionCommand(lote.TitularId, [.. lote.Documentos.Select(d => d.DocumentoId)],
            ContactoIdsSeleccionados: [confirmado.ContactoId], Pendientes: [.. lote.PendientesSinFecha!.Select(p => p.ComoPedido())])
        {
            CorreosConfirmados = [confirmado.Email],
            IdiomaConfirmado = confirmado.Idioma
        };
        (await arnes.EnvioAlCliente.Handle(pedido, default)).Error.Codigo.Should().Be("Reclamacion.ContactosDesactualizados");
        arnes.Mediador.Envios.Should().BeEmpty();
        arnes.Correo.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task La_Delegacion_tambien_exige_confirmar_el_correo_y_rechaza_un_envio_solo_de_Empresa()
    {
        var conversacion = await SembrarBuzonYConversacionAsync(_tenantA, _a.EmpresaId);
        var arnes = new Arnes(Runtime(_tenantA), new AlcanceDatosServiceFalso(), conversacion);
        var pedido = new EnviarReclamacionEmpresaEmpleadoraCommand(_a.EmpresaId, _a.SevillaId,
            [_a.DocAnaCertificadoId, _a.DocPlanId!.Value], [_a.SevillaId])
        {
            CorreosConfirmados = ["anterior@example.invalid"]
        };
        (await arnes.Envio.Handle(pedido, default)).Error.Codigo.Should().Be("Reclamacion.ContactosDesactualizados");
        var otroIdioma = pedido with { CorreosConfirmados = [CorreoSevilla], IdiomaConfirmado = IdiomaPreferido.Catalan };
        (await arnes.Envio.Handle(otroIdioma, default)).Error.Codigo.Should().Be("Reclamacion.IdiomaDesactualizado");
        var soloEmpresa = pedido with { DocumentoIds = [_a.DocPlanId!.Value], CorreosConfirmados = [CorreoSevilla] };
        (await arnes.Envio.Handle(soloEmpresa, default)).EsFallido.Should().BeTrue();
        arnes.Mediador.Envios.Should().BeEmpty();
        arnes.Correo.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_lote_del_Cliente_empresarial_de_una_seleccion_mixta_se_envia_a_los_contactos_que_ofrece()
    {
        var e = await SembrarSeleccionAsync();
        var conversacionId = await SembrarBuzonYConversacionAsync(e.Tenant, e.AlfaId);
        var contexto = Runtime(e.Tenant);
        var arnes = new Arnes(contexto, new AlcanceDatosServiceFalso(), conversacionId);

        var lotes = await arnes.DeSeleccion.Handle(
            new ObtenerLoteReclamacionDeSeleccionQuery(OrigenSeleccionReclamacion.Trabajadores, [e.AnaId, e.SaraId]), CancellationToken.None);
        var lote = lotes.Single(l => l.TitularId == e.ClienteNorteId);
        lote.Destinatarios.Should().ContainSingle("lo de Ana, equipos incluidos, va a su Empresa").Which.Email.Should().Be(CorreoDelCertificado);

        var resultado = await arnes.EnvioAlCliente.Handle(
            new EnviarReclamacionCommand(
                lote.TitularId, [.. lote.Documentos.Select(d => d.DocumentoId)],
                ContactoIdsSeleccionados: [.. lote.Destinatarios!.Select(d => d.ContactoId)],
                Pendientes: [.. lote.PendientesSinFecha!.Select(p => p.ComoPedido())]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        arnes.Mediador.Envios.Should().ContainSingle().Which.Destinatarios.Should().Equal(CorreoDelCertificado);
        arnes.Correo.Enviados.Should().BeEmpty("el envío real lo hace EnviarMensajeNuevoCommand, que aquí es un doble");
        var reclamacion = (await contexto.ReclamacionesDocumentales.Include(r => r.Documentos).ToListAsync()).Should().ContainSingle().Subject;
        reclamacion.ClienteId.Should().Be(e.ClienteNorteId);
        reclamacion.Documentos.Should().HaveCount(lote.Documentos.Count + lote.PendientesSinFecha!.Count);
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task De_un_Trabajador_en_dos_Centros_con_uno_marcado_solo_falta_lo_que_exige_ese(OrigenSeleccionReclamacion origen)
    {
        var e = await SembrarSeleccionAsync();

        var delNorte = await LotesDeAsync(e, origen, [e.IdDe(origen, norte: true)]);
        var deLosDos = await LotesDeAsync(e, origen, [e.IdDe(origen, norte: true), e.IdDe(origen, norte: false)]);

        ConDocumentos(delNorte).Should().BeEquivalentTo([(Guid?)e.AnaId, e.SaraId]);
        SinFechaDe(delNorte, e.AnaId).Should().BeEquivalentTo(Formacion, SinConfirmarDeAna);
        ConDocumentos(deLosDos).Should().BeEquivalentTo([(Guid?)e.AnaId, e.BeaId, e.SaraId]);
        SinFechaDe(deLosDos, e.AnaId).Should().BeEquivalentTo(Formacion, Altura, SinConfirmarDeAna);
        SinFechaDe(deLosDos, e.BeaId).Should().Equal(Altura);
    }

    [Fact]
    public async Task De_cada_Empresa_marcada_sale_lo_mismo_que_en_su_ficha()
    {
        var e = await SembrarSeleccionAsync();
        var arnes = new Arnes(Runtime(e.Tenant), new AlcanceDatosServiceFalso());

        var lotes = await LotesDeAsync(e, OrigenSeleccionReclamacion.Empresas, [e.AlfaId, e.BetaId]);

        foreach (var empresaId in new[] { e.AlfaId, e.BetaId })
        {
            var ficha = await arnes.Preventiva.Handle(new ObtenerReclamacionPreventivaEmpresaQuery(empresaId), CancellationToken.None);
            ficha.Lotes.Select(l => l.Ambito).Should().Equal(AmbitoAplicacion.Empresa, AmbitoAplicacion.Trabajador);
            lotes.Where(l => l.TitularId == empresaId).Should().BeEquivalentTo(ficha.Lotes, o => o.WithStrictOrdering());
        }
        lotes.Select(l => l.TitularId).Distinct().Should().BeEquivalentTo([e.AlfaId, e.BetaId]);
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task La_seleccion_solo_resta_sobre_la_Asignacion_de_Cartera(OrigenSeleccionReclamacion origen)
    {
        var e = await SembrarSeleccionAsync();
        var propio = e.IdDe(origen, norte: false);
        var ajeno = e.IdDe(origen, norte: true);

        (await LotesDeAsync(e, origen, [])).Should().BeEmpty("una selección vacía no es «todos»");
        (await LotesDeAsync(e, origen, [ajeno])).Should().NotBeEmpty("control: con acceso total sí tiene qué reclamar");
        (await LotesDeAsync(e, origen, [ajeno], e.SoloElSur())).Should().BeEmpty();
        (await LotesDeAsync(e, origen, [Guid.NewGuid()], e.SoloElSur())).Should().BeEmpty();

        var soloPropio = await LotesDeAsync(e, origen, [propio], e.SoloElSur());
        var conAjeno = await LotesDeAsync(e, origen, [propio, ajeno], e.SoloElSur());
        soloPropio.Should().NotBeEmpty();
        conAjeno.Should().BeEquivalentTo(soloPropio, o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task El_rol_Cliente_que_solo_ve_Trabajadores_de_Empresa_no_recibe_ningun_lote(OrigenSeleccionReclamacion origen)
    {
        var e = await SembrarSeleccionAsync();
        // El rol Cliente (portal): ve lo de su Cliente empresarial y no gestiona ninguna Empresa.
        var portal = new AlcanceDatosServiceFalso(
            clienteIds: [e.ClienteSurId], centroIds: [e.SurId], empresaIds: [e.AlfaId, e.BetaId], trabajadorIds: [e.AnaId, e.BeaId],
            empresaIdsParaGestion: []);

        var lotes = await LotesDeAsync(e, origen, [e.IdDe(origen, norte: true), e.IdDe(origen, norte: false)], portal);

        lotes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task El_rol_Cliente_que_ve_un_Trabajador_de_Subcontrata_solo_recibe_el_lote_de_su_Cliente_empresarial(OrigenSeleccionReclamacion origen)
    {
        var e = await SembrarSeleccionAsync();
        var portal = new AlcanceDatosServiceFalso(
            clienteIds: [e.ClienteNorteId], centroIds: [e.NorteId], empresaIds: [e.AlfaId], trabajadorIds: [e.AnaId, e.SaraId],
            empresaIdsParaGestion: [], ladoDeGestion: false);
        var marcados = origen == OrigenSeleccionReclamacion.Trabajadores
            ? [e.AnaId, e.BeaId, e.SaraId]
            : new List<Guid> { e.IdDe(origen, norte: true), e.IdDe(origen, norte: false) };

        var lotes = await LotesDeAsync(e, origen, marcados, portal);

        if (origen == OrigenSeleccionReclamacion.Empresas)
        {
            lotes.Should().BeEmpty("un Trabajador de Subcontrata no es de ninguna Empresa marcada");
            return;
        }

        var lote = lotes.Should().ContainSingle().Subject;
        lote.TitularId.Should().Be(e.ClienteNorteId);
        lote.EmpresaEmpleadora.Should().BeNull();
        ConDocumentos(lotes).Should().Equal(e.SaraId);
        SinFechaDe(lotes, e.SaraId).Should().Equal(Formacion);
        SinFechaDe(lotes, e.AnaId).Should().BeEmpty("lo de Ana es de su Empresa, que el portal no gestiona");
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task Un_identificador_de_otro_Tenant_no_da_ningun_lote(OrigenSeleccionReclamacion origen)
    {
        var propio = await SembrarSeleccionAsync();
        var otro = await SembrarSeleccionAsync();

        (await LotesDeAsync(propio, origen, [otro.IdDe(origen, norte: true)])).Should().BeEmpty();
        (await LotesDeAsync(otro, origen, [otro.IdDe(origen, norte: true)])).Should().NotBeEmpty("control: su propio Tenant sí lo ve");
    }
}