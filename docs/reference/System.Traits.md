# System.Traits

## Clone

`Clone()` duplicates the contents.

```csharp
abstract class Clone { }
```

## Eq

`==` and `!=` compare contents.

```csharp
abstract class Eq { }
```

## Hash

Contents decide the hash, so the type can be a key.

```csharp
abstract class Hash { }
```

## Ord

`<`, `<=`, `>` and `>=` compare members in order.

```csharp
abstract class Ord { }
```

## Show

`ToString()` and `$"{x}"` write the contents.

```csharp
abstract class Show { }
```
