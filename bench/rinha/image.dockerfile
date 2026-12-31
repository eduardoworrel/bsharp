FROM ubuntu:24.04
COPY rinha /rinha
ENTRYPOINT ["/rinha"]
