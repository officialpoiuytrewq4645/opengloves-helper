class SerialCommunication : public ICommunication {
  private:
    bool m_isOpen;

  public:
    SerialCommunication() {
      m_isOpen = false;
    }

    bool isOpen(){
      return m_isOpen;
    }

    void start(){
      //Serial.setTimeout(1000000);
      Serial.begin(SERIAL_BAUD_RATE);
      m_isOpen = true;
    }

    void output(char* data){
      Serial.print(data);
      Serial.flush();
    }

    //non-blocking: collects bytes until a full line has arrived (the old readBytesUntil stalled the loop up to 1s)
    bool readData(char* input){
      static char buffer[COMMAND_BUFFER_SIZE];
      static int length = 0;
      while (Serial.available()){
        char next = Serial.read();
        if (next == '\n' || next == '\r'){
          if (length == 0) continue;
          buffer[length] = 0;
          strcpy(input, buffer);
          length = 0;
          return true;
        }
        if (length < COMMAND_BUFFER_SIZE - 1) buffer[length++] = next;
        else length = 0; //overlong line, drop it
      }
      return false;
    }
};
