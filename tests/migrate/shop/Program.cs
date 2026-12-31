using Shop.Models;

var cart = new Cart();
cart.Add("tea", 3.5m, 2);
cart.Add("cup", 12m);
foreach (var line in cart.Receipt()) Console.WriteLine(line);
Console.WriteLine(cart.Total());
try { cart.Add("x", 1, 0); }
catch (ArgumentOutOfRangeException e) { Console.WriteLine(e.Message); }
