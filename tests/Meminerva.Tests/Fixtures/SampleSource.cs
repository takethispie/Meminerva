namespace Meminerva.Tests.Fixtures;

/// <summary>A small, self-contained C# program used to drive the indexer in tests.</summary>
public static class SampleSource
{
    public const string Code = """
using System;

namespace Shop.Orders
{
    public interface IPaymentGateway
    {
        bool Charge(decimal amount);
    }

    public interface INotifier
    {
        void Notify(string message);
    }

    /// <summary>Coordinates placing customer orders.</summary>
    public sealed class OrderService : IPaymentGateway
    {
        private readonly INotifier _notifier;

        public OrderService(INotifier notifier) => _notifier = notifier;

        /// <summary>Charges the customer then notifies them.</summary>
        public bool PlaceOrder(decimal total)
        {
            var charged = Charge(total);
            _notifier.Notify("order placed");
            return charged;
        }

        public bool Charge(decimal amount) => amount > 0m;
    }

    public sealed class EmailNotifier : INotifier
    {
        public void Notify(string message)
        {
            Console.WriteLine(message);
        }
    }
}
""";

    /// <summary>Same program with PlaceOrder's body changed, to exercise summary invalidation.</summary>
    public static readonly string ModifiedCode =
        Code.Replace("var charged = Charge(total);", "var charged = Charge(total);\n            Console.WriteLine(charged);");
}
