var seats = new Passenger[3];
seats[0] = new Passenger("Ann");

foreach (var passenger in seats)
    Console.WriteLine(passenger.Name.ToUpper());

record Passenger(string Name);
