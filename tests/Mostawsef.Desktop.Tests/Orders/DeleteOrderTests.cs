using System.Net;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mostawsef.Contracts.Common;
using Mostawsef.Contracts.Orders;
using Mostawsef.Contracts.Patients;
using Mostawsef.Desktop.Components;
using Mostawsef.Desktop.Tests.Infrastructure;
using Mostawsef.Desktop.ViewModels.Admin;
using Mostawsef.Desktop.ViewModels.Shell;
using static Mostawsef.Desktop.Tests.Infrastructure.TestServices;
using static Mostawsef.Desktop.Tests.Orders.OrderPages;

namespace Mostawsef.Desktop.Tests.Orders;

[Collection(UiTestCollection.Name)]
public class DeleteOrderTests : UiTestBase
{
    private const string ConfirmText = "Delete order ORD-000007? Its tests and all its payments will be deleted too. This cannot be undone.";

    private static string OrderPath(Guid id) => $"{OrdersPath}/{id}";

    /// <summary>Requests that loaded the Orders list (not one order).</summary>
    private static int ListLoads(TestServices app) =>
        app.Api.RequestsTo(HttpMethod.Get, OrdersPath).Count(r => r.RequestUri!.AbsolutePath == OrdersPath);

    private static async Task<(PortalShellViewModel Shell, OrdersViewModel Orders, OrderDetailsViewModel Details, Window Window)> OpenDetailsAsync(
        TestServices app)
    {
        app.Api.OnGet(OrderPath(PartlyPaid.Id), Details(PartlyPaid.Id) with { Version = 1 });
        var (shell, orders, window) = await ShowOrdersPageAsync(app);
        await orders.ViewCommand.ExecuteAsync(PartlyPaid);
        var details = Assert.IsType<OrderDetailsViewModel>(shell.CurrentPage);
        await WaitUntil(() => details.HasOrder);
        Dispatcher.UIThread.RunJobs();
        return (shell, orders, details, window);
    }

    /// <summary>Mona's details page (two order cards), inside the portal that has a dialog host.</summary>
    private static async Task<(PortalShellViewModel Shell, PatientDetailsViewModel Details, Window Window)> OpenPatientAsync(TestServices app)
    {
        app.Api.OnGet($"{PatientsPath}/{Mona.Id}/details", new PatientDetailsDto(Mona, [PartlyPaid, Unpaid]));
        var (shell, _, window) = await ShowOrdersPageAsync(app);
        shell.SelectedMenuIndex = shell.MenuItems.ToList().FindIndex(p => p.PageType == typeof(PatientsViewModel));
        var patients = Assert.IsType<PatientsViewModel>(shell.CurrentPage);
        await WaitUntil(() => !patients.IsLoading);
        await patients.OpenCommand.ExecuteAsync(Mona);
        var details = Assert.IsType<PatientDetailsViewModel>(shell.CurrentPage);
        await WaitUntil(() => details.Orders.Count == 2);
        Dispatcher.UIThread.RunJobs();
        return (shell, details, window);
    }

    private static void Click(Window window, Control target)
    {
        var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Deleting_from_order_details_asks_first_then_deletes_and_returns_to_a_reloaded_list()
    {
        using var app = Admin();
        app.Api.On(HttpMethod.Delete, OrderPath(PartlyPaid.Id), HttpStatusCode.NoContent);
        var (shell, orders, details, window) = await OpenDetailsAsync(app);
        Assert.True(Named<Button>(window, "DeleteOrderButton").IsEffectivelyVisible);
        var loadsBefore = ListLoads(app);

        var cancelled = details.DeleteOrderCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(ConfirmText, Texts(window));
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(false);
        await cancelled;
        Assert.Empty(app.Api.RequestsTo(HttpMethod.Delete, OrderPath(PartlyPaid.Id)));
        Assert.Same(details, shell.CurrentPage);

        var delete = details.DeleteOrderCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(true);
        await delete;
        await WaitUntil(() => !orders.IsLoading);
        Dispatcher.UIThread.RunJobs();

        var deleted = Assert.Single(app.Api.RequestsTo(HttpMethod.Delete, OrderPath(PartlyPaid.Id)));
        Assert.Equal("?version=1", deleted.RequestUri!.Query);
        Assert.Same(orders, shell.CurrentPage);
        Assert.True(ListLoads(app) > loadsBefore);
        Assert.Contains("Order deleted.", Toasts(window));
    }

    [AvaloniaFact]
    public async Task A_refused_delete_shows_the_reason_and_stays_on_the_order()
    {
        using var app = Admin();
        app.Api.On(HttpMethod.Delete, OrderPath(PartlyPaid.Id),
            _ => FakeApiHandler.Problem(HttpStatusCode.Conflict, ErrorCodes.ConcurrencyConflict));
        var (shell, _, details, window) = await OpenDetailsAsync(app);

        var delete = details.DeleteOrderCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(true);
        await delete;
        Dispatcher.UIThread.RunJobs();

        Assert.Same(details, shell.CurrentPage);
        Assert.True(details.HasOrder);
        Assert.Contains(
            "Someone else changed this record while you were editing. Close it and open it again to see the latest version.",
            Toasts(window));
    }

    [AvaloniaFact]
    public async Task The_delete_icon_on_an_orders_row_asks_then_removes_only_that_row_without_opening_it()
    {
        using var app = Admin();
        app.Api.On(HttpMethod.Delete, OrderPath(PartlyPaid.Id), HttpStatusCode.NoContent);
        // Wide enough that the actions column is inside the grid's visible area for a real click.
        var (shell, orders, window) = await ShowOrdersPageAsync(app, width: 1700);
        Dispatcher.UIThread.RunJobs();
        var loadsBefore = ListLoads(app);
        var row = window.GetVisualDescendants().OfType<DataGridRow>().First(r => r.DataContext is OrderListItemDto { Id: var id } && id == PartlyPaid.Id);
        var button = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DeleteOrderRowButton");
        Assert.True(button.IsEffectivelyVisible);

        // Cancel first: nothing is sent.
        Click(window, button);
        Assert.Same(orders, shell.CurrentPage);
        Assert.Contains(ConfirmText, Texts(window));
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(false);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(app.Api.RequestsTo(HttpMethod.Delete, OrderPath(PartlyPaid.Id)));

        Click(window, button);
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(true);
        await WaitUntil(() => orders.Items.Count == 1);
        Dispatcher.UIThread.RunJobs();

        var deleted = Assert.Single(app.Api.RequestsTo(HttpMethod.Delete, OrderPath(PartlyPaid.Id)));
        Assert.Equal("?version=1", deleted.RequestUri!.Query);
        Assert.Same(orders, shell.CurrentPage);
        Assert.Equal(Unpaid.Id, orders.Items.Single().Id);
        Assert.Equal(1, orders.TotalCount);
        Assert.Contains("Order deleted.", Toasts(window));
        // The last page lost a row in place: no list reload now, and the page's own delete does not mark it stale,
        // so leaving and coming back does not reload either.
        Assert.Equal(loadsBefore, ListLoads(app));
        var menu = shell.MenuItems.ToList();
        shell.SelectedMenuIndex = menu.FindIndex(p => p.PageType == typeof(PatientsViewModel));
        Dispatcher.UIThread.RunJobs();
        shell.SelectedMenuIndex = menu.FindIndex(p => p.PageType == typeof(OrdersViewModel));
        await WaitUntil(() => !orders.IsLoading);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(loadsBefore, ListLoads(app));
        Assert.Single(orders.Items);
    }

    [AvaloniaFact]
    public async Task A_refused_row_delete_keeps_the_row_and_says_why()
    {
        using var app = Admin();
        app.Api.On(HttpMethod.Delete, OrderPath(PartlyPaid.Id),
            _ => FakeApiHandler.Problem(HttpStatusCode.Conflict, ErrorCodes.ConcurrencyConflict));
        var (_, orders, window) = await ShowOrdersPageAsync(app);

        var delete = orders.DeleteCommand.ExecuteAsync(PartlyPaid);
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(true);
        await delete;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, orders.Items.Count);
        Assert.DoesNotContain("Order deleted.", Toasts(window));
        Assert.Contains(
            "Someone else changed this record while you were editing. Close it and open it again to see the latest version.",
            Toasts(window));
    }

    [AvaloniaFact]
    public async Task The_delete_button_on_a_patient_order_card_asks_then_removes_only_that_card()
    {
        using var app = Admin();
        app.Api.On(HttpMethod.Delete, OrderPath(PartlyPaid.Id), HttpStatusCode.NoContent);
        var (shell, details, window) = await OpenPatientAsync(app);

        var card = window.GetVisualDescendants().OfType<Card>().First(c => c.DataContext is OrderListItemDto { Id: var id } && id == PartlyPaid.Id);
        var button = card.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DeleteOrderButton");
        Click(window, button);

        // The button asks; it does not open the order like a click on the card does.
        var confirm = window.GetVisualDescendants().OfType<ConfirmDialog>().Single();
        Assert.Same(details, shell.CurrentPage);
        Assert.Contains(ConfirmText, Texts(window));
        confirm.Close(true);
        await WaitUntil(() => details.Orders.Count == 1);
        Dispatcher.UIThread.RunJobs();

        var deleted = Assert.Single(app.Api.RequestsTo(HttpMethod.Delete, OrderPath(PartlyPaid.Id)));
        Assert.Equal("?version=1", deleted.RequestUri!.Query);
        Assert.Equal(Unpaid.Id, details.Orders.Single().Id);
        Assert.Contains("Orders (1)", Texts(window));
        Assert.Contains("Order deleted.", Toasts(window));
    }

    [AvaloniaFact]
    public async Task A_failed_card_delete_keeps_the_card_and_says_why()
    {
        using var app = Admin();
        var (_, details, window) = await OpenPatientAsync(app);
        app.Api.FailWithNetworkError();

        var delete = details.DeleteOrderCommand.ExecuteAsync(PartlyPaid);
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<ConfirmDialog>().Single().Close(true);
        await delete;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, details.Orders.Count);
        Assert.DoesNotContain("Order deleted.", Toasts(window));
        Assert.NotEmpty(Toasts(window));
    }
}
