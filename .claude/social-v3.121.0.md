# v3.121.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-121-text-jobs-across-a-coordinator-cluster

## Facebook

InferHub 3.121: long-answer jobs now work across a cluster of coordinators. Submit a job on any of them and it goes to the one whose machines hold the model; poll it on whichever one your load balancer picks next.

With Jobs:Persistence=postgres a finished answer lives in the database the coordinators already share, so it can be read after the coordinator that produced it is gone. A job that was cut off says which coordinator stopped and is never run twice: the request itself is never stored.

https://blog.devart.solutions/blog/inferhub-3-121-text-jobs-across-a-coordinator-cluster

## X

InferHub 3.121: text jobs across a cluster of coordinators. Submit anywhere, poll anywhere, and with Postgres a finished answer outlives the coordinator that produced it. Cut-off jobs say so and are never run twice.

https://blog.devart.solutions/blog/inferhub-3-121-text-jobs-across-a-coordinator-cluster
