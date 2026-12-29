# Tripfinity walkthrough

A full run through the app, from listing a trip to settling the money. Follow it in order.

## Before you start

You need four accounts, each with a confirmed email and a wallet:

| Account | Notes |
| --- | --- |
| Bus marshal | Has a payout bank account in their own name |
| Taxi marshal | A marshal has one vehicle type, so the taxi needs its own account |
| Passenger | At least ₦38,000 in the wallet |
| Admin | Collects the commission |

Use separate browsers or private windows so everyone can stay signed in. Write down each wallet balance first.

## 1. Marshals list trips

**Bus marshal:** My trips → New trip

| Field | Value |
| --- | --- |
| From / To | Lagos / Abuja |
| Departure | 3 hours from now (at least 1 hour is required) |
| Fare per seat | 15,000 |
| Total seats / Seats on sale | 30 / 30 |

**Taxi marshal:** My trips → New trip

| Field | Value |
| --- | --- |
| Pickup / Drop-off | Ikeja Mall / Airport |
| Pickup time | 3 hours from now (at least 15 minutes is required) |
| Fare for the whole taxi | 8,000 |
| Passengers | 3 (4 at most) |

**Expect:** each trip appears under My trips as **Scheduled**.

## 2. Passenger books

1. Dashboard → Bus. The trip shows ₦15,000 and 30 seats.
2. Book 2 seats and pay from the wallet.
3. Dashboard → Taxi. Book 1 passenger.

**Expect:**

- Both bookings are **Confirmed**, each with a QR ticket.
- The bus has 28 seats left and the taxi has 2.

| Wallet | Bus | Taxi |
| --- | --- | --- |
| Passenger | −₦30,000 | −₦8,000 |
| Marshal (80%) | +₦24,000 | +₦6,400 |
| Admin (20%) | +₦6,000 | +₦1,600 |

A taxi has one fare, however many people ride.

## 3. Passenger checks wallet and tickets

- Wallet lists one payment for the bus and one for the taxi.
- My tickets lists both, and each ticket shows **Issued** and its QR code.

## 4. Marshal checks who is on board

Bus marshal: My trips → Manage on the Lagos trip.

**Expect:** Lagos → Abuja, **Scheduled**, and one passenger with 2 seats, booking **Confirmed**, ticket **Issued**.

## 5. Marshal scans the ticket

Go to Scan ticket and scan the passenger's QR code with the camera, or paste the text inside the QR code. The short
`TKT-` reference will not work: it is refused on purpose, so nobody can board with a guessed code.

| Try | Expect |
| --- | --- |
| The QR code | Good to board. The ticket becomes **Validated** |
| The same code again | Do not board: already validated |
| The `TKT-` reference | Do not board: not valid |
| The taxi ticket, as the bus marshal | Do not board: different vehicle |

## 6. Marshal starts the trip

On the bus trip, choose Start trip.

**Expect:** the trip is **In progress**. The scanned ticket stays **Validated**, and tickets nobody scanned become
**Expired**. Scanning the ticket again is still refused, and the trip can no longer be booked.

## 7. Marshal ends the trip

Choose End trip.

**Expect:** the trip is **Completed**, with no buttons left to start, end or cancel it.

## 8. Marshal cancels a trip

Taxi marshal: Manage → Cancel trip, with the reason "Vehicle breakdown".

**Expect:** the trip, booking and ticket are all **Cancelled**.

| Wallet | Change | Why |
| --- | --- | --- |
| Passenger | +₦8,000 | Full refund |
| Taxi marshal | −₦6,800 | The ₦6,400 they earned plus a ₦400 (5%) penalty |
| Admin | −₦1,200 | The ₦1,600 commission less the ₦400 penalty |

Each wallet shows this as a single entry.

## 9. Passenger cancels a booking

List another trip, book it, then cancel from the ticket page.

| When | Refund |
| --- | --- |
| More than 2 hours before departure | 80% |
| Less than 2 hours before departure | 60% |
| After departure | None |

**Expect:** the seat goes back on sale, and cancelling a second time is refused.

## 10. A trip nobody starts

List a taxi trip 15 minutes ahead and leave it until the time passes.

**Expect:** it stays **Scheduled** without a Start trip button, and it disappears from the passenger's list. The marshal can
still cancel it, which refunds everyone in full.

## 11. Marshal cashes out

Bus marshal: Wallet → Cash out ₦1,000.

**Expect:** the wallet drops by ₦1,000. Asking for the same amount again within a minute is refused.

## 12. Admin checks everything

- **Overview:** totals match the bookings that are still confirmed.
- **Trips:** Completed, Cancelled and Scheduled trips are all listed.
- **Bookings:** the bus booking is Confirmed and the taxi booking is Cancelled.
- **Wallet:** commission in, and the cancelled share out.
- **To review:** empty. Anything here is a payment the app could not confirm and an admin has to settle.
